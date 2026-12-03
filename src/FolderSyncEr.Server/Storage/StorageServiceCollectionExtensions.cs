using Microsoft.Extensions.Options;

namespace FolderSyncEr.Server.Storage;

public static class StorageServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="StorageOptions"/> and the configured <see cref="IBlobStorageService"/> implementation.
    /// </summary>
    public static IServiceCollection AddBlobStorage(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<StorageOptions>(configuration.GetSection(StorageOptions.SectionName));

        services.AddSingleton<IBlobStorageService>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<StorageOptions>>().Value;
            var provider = string.IsNullOrWhiteSpace(options.Provider) ? "Local" : options.Provider.Trim();

            return provider.ToLowerInvariant() switch
            {
                "local" => ActivatorUtilities.CreateInstance<LocalBlobStorageService>(sp),
                "s3" => ActivatorUtilities.CreateInstance<S3BlobStorageService>(sp),
                "smb" or "cifs" => ActivatorUtilities.CreateInstance<SmbBlobStorageService>(sp),
                "sftp" => ActivatorUtilities.CreateInstance<SftpBlobStorageService>(sp),
                "ftp" or "ftps" => ActivatorUtilities.CreateInstance<FtpBlobStorageService>(sp),
                _ => throw new InvalidOperationException(
                    $"Unsupported Storage:Provider '{options.Provider}'. Supported providers: Local, S3, Smb, Sftp, Ftp.")
            };
        });

        return services;
    }
}
