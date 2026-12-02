using System;
using System.Net.Http;
using System.Net.Security;
using FolderSyncEr.Client.Platform;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FolderSyncEr.Client.Api;

public sealed class AccountApiBundle : IDisposable
{
    public AuthTokenManager TokenManager { get; }
    public IFileSyncApi Api { get; }
    private readonly HttpClient? _ownedHttpClient;

    public AccountApiBundle(AuthTokenManager tokenManager, IFileSyncApi api, HttpClient? ownedHttpClient = null)
    {
        TokenManager = tokenManager ?? throw new ArgumentNullException(nameof(tokenManager));
        Api = api ?? throw new ArgumentNullException(nameof(api));
        _ownedHttpClient = ownedHttpClient;
    }

    public void Dispose()
    {
        _ownedHttpClient?.Dispose();
    }
}

public interface IAccountApiFactory
{
    AccountApiBundle Create(
        string accountId,
        string serverUrl,
        Func<bool> allowUntrustedCertificates,
        ILoggerFactory? loggerFactory = null);
}

public sealed class AccountApiFactory : IAccountApiFactory
{
    private readonly ISecretStore _secretStore;
    private readonly ILoggerFactory _defaultLoggerFactory;

    public AccountApiFactory(ISecretStore secretStore, ILoggerFactory? defaultLoggerFactory = null)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _defaultLoggerFactory = defaultLoggerFactory ?? NullLoggerFactory.Instance;
    }

    public AccountApiBundle Create(
        string accountId,
        string serverUrl,
        Func<bool> allowUntrustedCertificates,
        ILoggerFactory? loggerFactory = null)
    {
        var lf = loggerFactory ?? _defaultLoggerFactory;
        var tokenManager = new AuthTokenManager(_secretStore, lf.CreateLogger<AuthTokenManager>(), accountId);

        var primaryHandler = new SocketsHttpHandler();
        primaryHandler.SslOptions.RemoteCertificateValidationCallback = (sender, cert, chain, sslErrors) =>
        {
            if (sslErrors == SslPolicyErrors.None)
            {
                return true;
            }

            try
            {
                return allowUntrustedCertificates();
            }
            catch
            {
                return false;
            }
        };

        var authHandler = new AuthHeaderHandler(tokenManager, lf.CreateLogger<AuthHeaderHandler>())
        {
            InnerHandler = primaryHandler
        };

        var httpClient = new HttpClient(authHandler, disposeHandler: true);
        var apiClient = new FileSyncApiClient(httpClient, tokenManager, lf.CreateLogger<FileSyncApiClient>());
        if (!string.IsNullOrWhiteSpace(serverUrl))
        {
            apiClient.ServerUrl = serverUrl.Trim().TrimEnd('/');
        }

        return new AccountApiBundle(tokenManager, apiClient, httpClient);
    }
}
