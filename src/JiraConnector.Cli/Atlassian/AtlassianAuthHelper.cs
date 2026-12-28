using System.Net.Http.Headers;
using System.Text;
using JiraConnector.Cli.Models.Configuration;

namespace JiraConnector.Cli.Atlassian;

internal static class AtlassianAuthHelper
{
    public static void ApplyAuthorizationHeader(
        HttpRequestMessage request,
        AtlassianAuthMode authMode,
        string? email,
        string? apiToken,
        string? personalAccessToken,
        string serviceName)
    {
        switch (authMode)
        {
            case AtlassianAuthMode.Cloud:
                if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(apiToken))
                {
                    throw new InvalidOperationException(
                        $"{serviceName} Cloud authentication requires both Email and ApiToken to be configured via user-secrets or environment variables.");
                }

                var rawCredentials = $"{email}:{apiToken}";
                var encodedCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(rawCredentials));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encodedCredentials);
                break;

            case AtlassianAuthMode.DataCenter:
                if (string.IsNullOrWhiteSpace(personalAccessToken))
                {
                    throw new InvalidOperationException(
                        $"{serviceName} DataCenter authentication requires PersonalAccessToken to be configured via user-secrets or environment variables.");
                }

                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", personalAccessToken);
                break;

            default:
                throw new InvalidOperationException($"Unsupported authentication mode: {authMode}");
        }
    }

    public static bool IsSupportedImageExtension(string fileName, IReadOnlyCollection<string> supportedExtensions)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return false;
        }

        var extension = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(extension))
        {
            return false;
        }

        foreach (var supported in supportedExtensions)
        {
            if (string.Equals(extension, supported, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<byte[]> DownloadBytesToMemoryAsync(
        HttpClient httpClient,
        string url,
        long maxBytes,
        Action<HttpRequestMessage> applyAuth,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("Attachment URL cannot be empty.", nameof(url));
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        applyAuth(request);

        using var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        if (response.Content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
        {
            throw new InvalidOperationException(
                $"Attachment exceeds maximum allowed size ({contentLength} > {maxBytes} bytes).");
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var memoryStream = new MemoryStream();

        var buffer = new byte[81920];
        long totalRead = 0;

        while (true)
        {
            var read = await responseStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)
                .ConfigureAwait(false);

            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new InvalidOperationException(
                    $"Attachment stream exceeded maximum allowed size ({maxBytes} bytes).");
            }

            memoryStream.Write(buffer, 0, read);
        }

        return memoryStream.ToArray();
    }

    public static string NormalizeBaseUrl(string baseUrl)
    {
        return baseUrl.Trim().TrimEnd('/');
    }
}
