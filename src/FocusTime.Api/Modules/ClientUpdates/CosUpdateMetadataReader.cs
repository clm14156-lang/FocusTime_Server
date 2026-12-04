using System.Net;
using FocusTime.Api.Modules.Identity;

namespace FocusTime.Api.Modules.ClientUpdates;

public interface IUpdateMetadataReader
{
    Task<byte[]> ReadAsync(string relativeKey, int maximumBytes, CancellationToken cancellationToken);
}

public sealed class CosUpdateMetadataReader(HttpClient client, ICosUpdateSigner signer) : IUpdateMetadataReader
{
    public async Task<byte[]> ReadAsync(string relativeKey, int maximumBytes, CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            var token = deadline.Token;
            using var request = new HttpRequestMessage(HttpMethod.Get, signer.Sign(relativeKey).Url);
            request.Headers.CacheControl = new() { NoCache = true };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > maximumBytes ||
                response.Content.Headers.ContentEncoding.Count != 0)
                throw UpdateStorage.Unavailable();
            await using var input = await response.Content.ReadAsStreamAsync(token);
            using var output = new MemoryStream();
            var buffer = new byte[32768];
            int count;
            while ((count = await input.ReadAsync(buffer, token)) != 0)
            {
                if (output.Length + count > maximumBytes) throw UpdateStorage.Unavailable();
                output.Write(buffer, 0, count);
            }
            return output.ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (AuthFault) { throw; }
        catch (Exception exception) when (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            // HttpClient exceptions can contain the full signed URI. Do not retain the inner exception.
            throw UpdateStorage.Unavailable();
        }
    }
}
