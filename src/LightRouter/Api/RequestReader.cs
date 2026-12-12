using System.Text;
using Microsoft.AspNetCore.Http;

namespace LightRouter.Api;

public static class RequestReader
{
    public sealed record BodyResult(byte[]? Body, string? Error, int Status)
    {
        public bool Ok => Body is not null;
    }

    /// <summary>Reads a request body with a hard byte cap (never buffers more than max + 64KB).</summary>
    public static async Task<BodyResult> ReadAsync(HttpRequest request, long maxBytes, CancellationToken ct)
    {
        if (request.ContentLength is long declared && declared > maxBytes)
            return new BodyResult(null, $"Request body is too large (limit {maxBytes} bytes).", StatusCodes.Status413PayloadTooLarge);

        await using var buffer = new MemoryStream(capacity: (int)Math.Min(maxBytes, 256 * 1024));
        var chunk = new byte[16 * 1024];
        long total = 0;
        try
        {
            int read;
            while ((read = await request.Body.ReadAsync(chunk, ct)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    return new BodyResult(null, $"Request body exceeds the {maxBytes} byte limit.", StatusCodes.Status413PayloadTooLarge);
                buffer.Write(chunk, 0, read);
            }
        }
        catch (BadHttpRequestException ex)
        {
            return new BodyResult(null, "Malformed request body: " + ex.Message, ex.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new BodyResult(null, "Request canceled.", 499);
        }

        return new BodyResult(buffer.ToArray(), null, 200);
    }
}
