namespace CraftConsole.Infrastructure.Http;

public class DownloadService
{
    private readonly HttpClient _http;

    public DownloadService(HttpClient http)
    {
        _http = http;
    }

    /// <summary>
    /// Downloads beside the destination and moves it into place once complete, so neither a
    /// failure nor the panel closing leaves a cut-off file that looks finished, and an existing
    /// file (perhaps a running server's jar) is never half overwritten.
    /// </summary>
    public async Task DownloadFileAsync(
        string url,
        string destinationPath,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        var total = response.Content.Headers.ContentLength ?? -1L;
        await using var content = await response.Content.ReadAsStreamAsync(ct);
        var partialPath = destinationPath + ".partial";
        try
        {
            await using (var file = File.Create(partialPath))
            {
                var buffer = new byte[81920];
                long downloaded = 0;
                int read;

                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;
                    if (total > 0) progress?.Report((double)downloaded / total);
                }
            }
            File.Move(partialPath, destinationPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(partialPath); } catch { /* best-effort cleanup */ }
            throw;
        }
    }
}
