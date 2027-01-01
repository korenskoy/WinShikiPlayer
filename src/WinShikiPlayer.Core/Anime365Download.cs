using System.Buffers.Binary;
using System.Net;

namespace WinShikiPlayer.Core;

public sealed partial class Anime365VideoClient
{
    public static bool CanSave(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == "https" &&
        Path.GetExtension(uri.AbsolutePath).ToLowerInvariant() is "" or ".mp4";

    public async Task SaveAsync(int translationId, int height, string path, CancellationToken ct = default, Func<bool>? stillSelected = null)
    {
        if (!Path.GetExtension(path).Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Выберите файл MP4.");
        var playback = await ResolveAsync(translationId, ct);
        if (!playback.Streams.TryGetValue(height, out var url) || !CanSave(url))
            throw new InvalidDataException("Для этого качества нет прямого MP4.");
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $"{Guid.NewGuid():N}.mp4");
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            var headers = response.Content.Headers;
            var mime = headers.ContentType?.MediaType?.ToLowerInvariant();
            var generic = mime is null or "application/octet-stream" or "binary/octet-stream";
            if (response.StatusCode != HttpStatusCode.OK || headers.Contains("Content-Range") ||
                headers.ContentLength is <= 0 || mime is not ("video/mp4" or "application/mp4") &&
                !(generic && url.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException();

            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true))
            {
                await response.Content.CopyToAsync(file, ct);
                if (headers.ContentLength is long length && file.Length != length) throw new InvalidDataException();
                await file.FlushAsync(ct);
                await VerifyBoxesAsync(file, ct);
            }
            if (validateMedia != null) await validateMedia(temporary, ct);
            ct.ThrowIfCancellationRequested();
            // The caller's UI context serializes this check and the synchronous rename with selection changes.
            if (stillSelected != null && !stillSelected()) throw new OperationCanceledException();
            File.Move(temporary, path, overwrite: true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException("Не удалось сохранить файл. Проверьте доступ к папке и наличие полного MP4.");
        }
        finally { File.Delete(temporary); }
    }

    private static async Task VerifyBoxesAsync(FileStream file, CancellationToken ct)
    {
        var header = new byte[16];
        bool movie = false, media = false;
        for (long offset = 0; offset < file.Length;)
        {
            file.Position = offset;
            await file.ReadExactlyAsync(header.AsMemory(0, 8), ct);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            int prefix = 8;
            if (size == 1)
            {
                await file.ReadExactlyAsync(header.AsMemory(8), ct);
                size = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8));
                prefix = 16;
            }
            if (size < prefix || size > file.Length - offset) throw new InvalidDataException();
            if (offset == 0 && (!header.AsSpan(4, 4).SequenceEqual("ftyp"u8) || size < prefix + 8))
                throw new InvalidDataException();
            if (size > prefix)
            {
                movie |= header.AsSpan(4, 4).SequenceEqual("moov"u8);
                media |= header.AsSpan(4, 4).SequenceEqual("mdat"u8);
            }
            offset += size;
        }
        if (!movie || !media) throw new InvalidDataException();
    }
}
