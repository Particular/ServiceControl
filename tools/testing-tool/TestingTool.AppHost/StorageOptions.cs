using Particular.Aspire.Hosting.ServicePlatform.MessageBodyStorage;

namespace TestingTool.AppHost;

/// <summary>
/// ServiceControl storage from the --storage, --azure-blob-body-storage and --s3-* command-line options. The body storage
/// options apply only to SQL Server and PostgreSQL storage, because RavenDB keeps message bodies itself.
/// </summary>
public record StorageOptions(StorageType Type, string? AzureBlobConnectionString, S3BodyStorageOptions? S3)
{
    public static StorageOptions Parse(CliOptions options)
    {
        var type = options.GetValue("storage", StorageType.RavenDb);

        var azureBlobConnectionString = options.GetValueOrDefault("azure-blob-body-storage");
        if (azureBlobConnectionString is not null && string.IsNullOrWhiteSpace(azureBlobConnectionString))
        {
            throw new ArgumentException("--azure-blob-body-storage requires a non-blank Azure Storage connection string.");
        }

        return new StorageOptions(type, azureBlobConnectionString, S3BodyStorageOptions.Parse(options, azureBlobConnectionString is not null));
    }

    /// <summary>
    /// The message body storage in the Azure Blob container or under the S3 key prefix named <paramref name="location"/>.
    /// Without a location, the Aspire package derives one from the database and schema. The file system storage is always
    /// the volume the package creates for the database and schema.
    /// </summary>
    public MessageBodyStorageProvider BodyStorage(string? location = null)
    {
        if (AzureBlobConnectionString is not null)
        {
            return MessageBodyStorageAzureBlob.FromConnectionString(Literal(AzureBlobConnectionString), location);
        }

        if (S3 is not null)
        {
            return new MessageBodyStorageS3(
                Literal(S3.Bucket),
                location is null ? null : location + "/",
                S3.Region,
                OptionalLiteral(S3.ServiceUrl),
                OptionalLiteral(S3.AccessKeyId),
                OptionalLiteral(S3.SecretAccessKey));
        }

        return new MessageBodyStorageFileSystem();
    }

    static ReferenceExpression Literal(string value) => ReferenceExpression.Create($"{value}");

    static ReferenceExpression? OptionalLiteral(string? value) => value is null ? null : Literal(value);
}
