// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Api.CompositionRoot;

using Chaos.Mongo;
using Chaos.Mongo.GridFS;
using MongoDB.Bson;
using Serilog;
using ShadowDrop.Api.Configuration;
using ShadowDrop.Api.Downloads;
using ShadowDrop.Api.Health;
using ShadowDrop.Api.Infrastructure.Mongo;
using ShadowDrop.Api.Infrastructure.Security;
using ShadowDrop.Api.Shares;
using ShadowDrop.Api.Status;
using ShadowDrop.Api.Uploads;

public static class DependencyInjection
{
    private const Int64 RequestBodyHeadroomBytes = 16L * 1024 * 1024;

    public static WebApplicationBuilder ConfigureServices(this WebApplicationBuilder builder, ILogger logger)
    {
        builder.ConfigureDefaultLogging();

        logger.Information("Configuring services...");
        var shadowDropOptions = ShadowDropOptionsBinding.BindAndValidate(builder.Configuration, builder.Environment.ContentRootPath);

        builder.Services.AddSingleton(shadowDropOptions);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IReadinessCheck, CompositeReadinessCheck>();
        builder.Services.AddSingleton<CleanupRunStatus>();
        builder.Services.AddSingleton<OperationalStatusService>();
        builder.Services.AddSingleton(ScopedUploadStatusAuthorizationOptions.Default);

        var mongoRequired = shadowDropOptions.RequiresMongo;
        if (mongoRequired)
        {
            MongoSerialization.EnsureConfigured();
            var mongo = builder.Services.AddMongo(shadowDropOptions.Mongo.ConnectionString,
                                                  shadowDropOptions.Mongo.DatabaseName,
                                                  options =>
                                                  {
                                                      options.UseDefaultCollectionNames = false;
                                                      options.RunConfiguratorsOnStartup = false;
                                                      options.AddMapping<MongoUploadedFileDocument>("uploaded_files");
                                                      options.AddMapping<MongoShareDocument>("shares");
                                                      options.AddMapping<MongoShareOperationClaimDocument>("share_operation_claims");
                                                      options.AddMapping<MongoAdminTokenCredentialDocument>("admin_tokens");
                                                      options.AddMapping<MongoUploadCredentialDocument>("upload_credentials");
                                                  })
                               .WithConfigurator<ShadowDropMongoConfigurator>();
            if (shadowDropOptions.Storage.Provider == BlobStorageProvider.MongoGridFs)
            {
                mongo.WithGridFS(grid => grid.WithBucket<BsonDocument, Guid>(shadowDropOptions.Storage.GridFsBucketName));
            }

            builder.Services.AddSingleton<IOperationalDependencyProbe, MongoOperationalDependencyProbe>();
        }

        if (shadowDropOptions.Storage.Provider == BlobStorageProvider.S3)
        {
            builder.Services.AddSingleton<IS3Client, AwsS3Client>();
            builder.Services.AddSingleton<IOperationalDependencyProbe, S3OperationalDependencyProbe>();
        }

        if (shadowDropOptions.Metadata.Provider == MetadataProvider.LiteDb)
        {
            builder.Services.AddSingleton<IOperationalDependencyProbe, LiteDbOperationalDependencyProbe>();
        }

        if (shadowDropOptions.Storage.Provider == BlobStorageProvider.FileSystem)
        {
            builder.Services.AddSingleton<IOperationalDependencyProbe, FileSystemOperationalDependencyProbe>();
        }

        // Keep Kestrel's body-size ceiling above the configured upload limit so the reader's friendly UploadPayloadTooLargeException
        // stays authoritative instead of Kestrel aborting the request first.
        var maxRequestBodySize = ResolveMaxRequestBodySize(shadowDropOptions.Upload.MaxBytes);
        builder.WebHost.ConfigureKestrel(kestrelOptions => kestrelOptions.Limits.MaxRequestBodySize = maxRequestBodySize);

        if (shadowDropOptions.ApiExposure.EnableAdminOperations
            || shadowDropOptions.ApiExposure.UploadsEnabled
            || shadowDropOptions.ApiExposure.EnablePublicDownloads)
        {
            switch (shadowDropOptions.Storage.Provider)
            {
                case BlobStorageProvider.FileSystem:
                    builder.Services.AddSingleton<IBlobStorage, LocalBlobStorage>();
                    break;
                case BlobStorageProvider.MongoGridFs:
                    builder.Services.AddSingleton<IBlobStorage, MongoGridFsBlobStorage>();
                    break;
                case BlobStorageProvider.S3:
                    builder.Services.AddSingleton<IBlobStorage>(services =>
                                                                    new S3BlobStorage(shadowDropOptions,
                                                                                      services.GetRequiredService<IS3Client>(),
                                                                                      services.GetRequiredService<ILogger<S3BlobStorage>>()));
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported blob storage provider: {shadowDropOptions.Storage.Provider}.");
            }

            if (shadowDropOptions.Metadata.Provider == MetadataProvider.LiteDb)
            {
                builder.Services.AddSingleton<IUploadedFileMetadataRepository, LiteDbUploadedFileMetadataRepository>();
                builder.Services.AddSingleton<IShareMetadataRepository, LiteDbShareMetadataRepository>();
                builder.Services.AddSingleton<IShareOperationClaimRepository, LiteDbShareOperationClaimRepository>();
            }
            else
            {
                builder.Services.AddSingleton<IUploadedFileMetadataRepository, MongoUploadedFileMetadataRepository>();
                builder.Services.AddSingleton<IShareMetadataRepository, MongoShareMetadataRepository>();
                builder.Services.AddSingleton<IShareOperationClaimRepository, MongoShareOperationClaimRepository>();
            }

            builder.Services.AddSingleton<ShareCreationClaimReconciler>();
            builder.Services.AddSingleton<ShareCleanupService>();
            builder.Services.AddSingleton<UploadSweepService>();
            if (mongoRequired)
            {
                builder.Services.AddSingleton<IShareCleanupCoordinator, MongoShareCleanupCoordinator>();
            }
            else
            {
                builder.Services.AddSingleton<IShareCleanupCoordinator, InProcessShareCleanupCoordinator>();
            }

            builder.Services.AddSingleton<ShareCleanupRunner>();
            builder.Services.AddHostedService<ShareCleanupHostedService>();
            builder.Services.AddSingleton<IOperationalStatisticsProvider, OperationalStatisticsProvider>();
        }

        if (shadowDropOptions.ApiExposure.EnableAdminOperations || shadowDropOptions.ApiExposure.UploadsEnabled)
        {
            if (shadowDropOptions.Metadata.Provider == MetadataProvider.LiteDb)
            {
                builder.Services.AddSingleton<IUploadCredentialRepository, LiteDbUploadCredentialRepository>();
            }
            else
            {
                builder.Services.AddSingleton<IUploadCredentialRepository, MongoUploadCredentialRepository>();
            }

            builder.Services.AddSingleton<UploadCredentialService>();
            builder.Services.AddSingleton<CreateShareService>();
            builder.Services.AddSingleton<UploadPersistenceService>();
        }

        if (shadowDropOptions.ApiExposure.EnableAdminOperations)
        {
            if (shadowDropOptions.Metadata.Provider == MetadataProvider.LiteDb)
            {
                builder.Services.AddSingleton<IAdminTokenCredentialRepository, LiteDbAdminTokenCredentialRepository>();
            }
            else
            {
                builder.Services.AddSingleton<IAdminTokenCredentialRepository, MongoAdminTokenCredentialRepository>();
            }

            builder.Services.AddSingleton<AdminTokenService>();
            builder.Services.AddSingleton<ShareRevocationService>();
            builder.Services.AddSingleton<ShareListService>();
            builder.Services.AddSingleton<ShareInspectionService>();
        }

        if (shadowDropOptions.ApiExposure.EnablePublicDownloads)
        {
            builder.Services.AddSingleton<DownloadFileService>();
        }

        return builder;
    }

    internal static Int64 ResolveMaxRequestBodySize(Int64 maxUploadBytes) =>
        maxUploadBytes > Int64.MaxValue - RequestBodyHeadroomBytes
            ? Int64.MaxValue
            : maxUploadBytes + RequestBodyHeadroomBytes;
}
