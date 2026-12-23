using Google.Api.Gax.Grpc;
using Google.Apis.Auth.OAuth2;
using Google.Cloud.Vision.V1;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services;

/// <summary>
/// Platformun Google Vision servis hesabı (<c>GoogleVision:CredentialsPath</c> ya da <c>GoogleVision:CredentialsJson</c>): otelin
/// kendi API anahtarı yoksa yedek. Tek (singleton) gRPC istemcisi; kimlik platformundur, otel bilgisi taşımaz.
/// </summary>
public sealed class PlatformVisionClient(IConfiguration configuration, ILogger<PlatformVisionClient> logger) : IDisposable
{
    private readonly SemaphoreSlim _clientLock = new(1, 1);
    private ImageAnnotatorClient? _client;

    private string? CredentialsPath => configuration["GoogleVision:CredentialsPath"];
    private string? CredentialsJson => configuration["GoogleVision:CredentialsJson"];

    public bool IsConfigured => !string.IsNullOrWhiteSpace(CredentialsJson)
        || (!string.IsNullOrWhiteSpace(CredentialsPath) && File.Exists(CredentialsPath));

    public void Dispose() => _clientLock.Dispose();

    public async Task<(ImageAnnotatorClient? Client, string? Error)> GetClientAsync(CancellationToken ct)
    {
        if (_client != null) return (_client, null);
        await _clientLock.WaitAsync(ct);
        try
        {
            if (_client != null) return (_client, null);
            // Tür denetimli yükleme: yalnız servis hesabı anahtarı kabul edilir.
            var factory = !string.IsNullOrWhiteSpace(CredentialsJson)
                ? CredentialFactory.FromJson<ServiceAccountCredential>(CredentialsJson)
                : CredentialFactory.FromFile<ServiceAccountCredential>(CredentialsPath!);
            var credential = factory.ToGoogleCredential().CreateScoped("https://www.googleapis.com/auth/cloud-platform");
            _client = await new ImageAnnotatorClientBuilder { Credential = credential }.BuildAsync(ct);
            return (_client, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Platform Vision istemcisi oluşturulamadı.");
            return (null, "Google Vision servisine bağlanılamadı.");
        }
        finally
        {
            _clientLock.Release();
        }
    }

    public static async Task<string?> ExtractFromImageAsync(ImageAnnotatorClient client, byte[] bytes, CancellationToken ct)
    {
        var image = Image.FromBytes(bytes);
        var annotation = await client.DetectDocumentTextAsync(
            image, context: null, callSettings: CallSettings.FromCancellationToken(ct));
        return annotation?.Text;
    }

    public static async Task<string?> ExtractFromPdfAsync(ImageAnnotatorClient client, byte[] bytes, CancellationToken ct)
    {
        var request = new AnnotateFileRequest
        {
            InputConfig = new InputConfig
            {
                Content = ByteString.CopyFrom(bytes),
                MimeType = "application/pdf"
            },
            Features = { new Feature { Type = Feature.Types.Type.DocumentTextDetection } },
            Pages = { 1 }
        };

        var response = await client.BatchAnnotateFilesAsync(
            new BatchAnnotateFilesRequest { Requests = { request } },
            CallSettings.FromCancellationToken(ct));

        var pageResponse = response.Responses.FirstOrDefault()?.Responses.FirstOrDefault();
        return pageResponse?.FullTextAnnotation?.Text;
    }
}
