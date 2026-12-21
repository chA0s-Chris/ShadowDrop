// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests;

using FluentAssertions;
using LiteDB;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using NUnit.Framework;
using Serilog.Core;
using Serilog.Events;
using ShadowDrop.Api;
using ShadowDrop.Api.Configuration;
using ShadowDrop.Api.Infrastructure.Security;
using ShadowDrop.Api.Shares;
using ShadowDrop.Api.Uploads;
using ShadowDrop.Cli.Downloads;
using ShadowDrop.Contracts;
using ShadowDrop.Crypto;
using ShadowDrop.Tests.Uploads;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;

[TestFixture]
[NonParallelizable]
public sealed class ApiWalkingSkeletonTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const String VisibleAsciiPattern = @"^[\x21-\x7E]*$";

    [Test]
    public async Task HealthEndpoint_ShouldBeAvailableWithoutAuthentication()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();

        var response = await client.GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Test]
    public async Task ManagementEndpoint_ShouldRequireValidAdminBearerToken()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();

        var unauthenticatedResponse = await client.GetAsync("/api/admin/management/ping");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var authenticatedResponse = await client.GetAsync("/api/admin/management/ping");

        unauthenticatedResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        authenticatedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Test]
    public async Task AdminShareList_ShouldUseSharedErrors_AndReturnProtocolPage()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();

        // Bound to `active`, so replaying it under a different filter set must be rejected rather than silently
        // continuing a walk the caller never started.
        var boundToActive = new ShareListCursor(OperationalStatusProtocol.CurrentVersion,
                                                [ShareListStatuses.Active],
                                                DateTimeOffset.Parse("2026-08-03T12:00:00Z").ToUnixTimeMilliseconds(),
                                                Guid.Parse("80000000-0000-0000-0000-000000000001")).Encode();

        var unauthorized = await client.GetAsync("/api/admin/shares");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var invalid = await client.GetAsync("/api/admin/shares?status=unknown&pageSize=0&cursor=bad");
        var malformedCursor = await client.GetAsync("/api/admin/shares?cursor=not-base64url!!");
        var mismatchedCursor = await client.GetAsync($"/api/admin/shares?status={ShareListStatuses.Expired}&cursor={boundToActive}");
        var success = await client.GetAsync("/api/admin/shares?pageSize=200");

        unauthorized.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await unauthorized.Content.ReadFromJsonAsync<OperationalErrorContract>())!.Reason.Should().Be(OperationalErrorReasons.Unauthorized);

        // A request invalid in both its filters and its cursor reports the filter problem, because cursor validity is
        // only defined relative to an already-known-good filter set.
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await invalid.Content.ReadFromJsonAsync<OperationalErrorContract>())!.Reason.Should().Be(OperationalErrorReasons.InvalidRequest);

        malformedCursor.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await malformedCursor.Content.ReadFromJsonAsync<OperationalErrorContract>())!.Reason.Should().Be(OperationalErrorReasons.InvalidCursor);
        mismatchedCursor.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await mismatchedCursor.Content.ReadFromJsonAsync<OperationalErrorContract>())!.Reason.Should().Be(OperationalErrorReasons.InvalidCursor);

        success.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await success.Content.ReadFromJsonAsync<ShareListPageContract>();
        page.Should().BeEquivalentTo(new ShareListPageContract(OperationalStatusProtocol.CurrentVersion, [], null, 0));
    }

    [Test]
    public async Task AdminShareList_ShouldAuditEveryOutcome_WithoutRecordingRequestDetails()
    {
        var sink = new CapturingLogSink();
        await using var fixture = new TestApiFactory();
        using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton<ILogEventSink>(sink)));
        using var client = host.CreateClient();

        // The audit filter is mapped outside the bearer-token filter precisely so rejected credentials stay
        // observable, so the unauthorized request has to produce a record just like the accepted ones.
        var unauthorized = await client.GetAsync("/api/admin/shares?status=active&cursor=leaked-cursor-value");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var invalid = await client.GetAsync("/api/admin/shares?status=leaked-status-value");
        var success = await client.GetAsync("/api/admin/shares?pageSize=1");

        unauthorized.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        success.StatusCode.Should().Be(HttpStatusCode.OK);

        var bootstrapToken = fixture.BootstrapToken;
        var audits = sink.Events
                         .Where(logEvent => Scalar(logEvent, "Operation") == "admin-share-list")
                         .ToArray();

        audits.Select(logEvent => Scalar(logEvent, "Outcome")).Should().Equal("unauthorized", "invalid-request", "success");
        audits.Select(logEvent => Scalar(logEvent, "HttpStatus")).Should().Equal("401", "400", "200");
        audits.Should().OnlyContain(logEvent => logEvent.Exception == null);
        audits.Should().OnlyContain(logEvent => Scalar(logEvent, "ElapsedMilliseconds") != null);
        audits.Select(logEvent => logEvent.RenderMessage()).Should().OnlyContain(message => !message.Contains("leaked-cursor-value", StringComparison.Ordinal)
                                                                                            && !message.Contains(
                                                                                                "leaked-status-value", StringComparison.Ordinal)
                                                                                            && !message.Contains(
                                                                                                bootstrapToken, StringComparison.Ordinal));
    }

    [Test]
    public async Task AdministrativeShareQueries_ShouldNotBeMapped_WhenAdministrativeOperationsAreDisabled()
    {
        await using var fixture = new TestApiFactory(false);
        using var client = fixture.CreateClient();

        var listResponse = await client.GetAsync("/api/admin/shares");
        var inspectionResponse = await client.GetAsync($"/api/admin/shares/{Guid.NewGuid():D}");

        listResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
        inspectionResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task AdminShareList_ShouldFailWholeRequest_WhenBatchFileProjectionIsUnusable([Values] Boolean projectionThrows)
    {
        var sink = new CapturingLogSink();
        var share = new ShareListRecord(Guid.Parse("80000000-0000-0000-0000-000000000001"),
                                        DateTimeOffset.Parse("2026-08-03T10:00:00Z"),
                                        DateTimeOffset.Parse("2026-08-04T10:00:00Z"),
                                        null,
                                        ShareCleanupState.Pending,
                                        null,
                                        [],
                                        [Guid.NewGuid()]);

        // Either the batch provider fails outright or it silently returns fewer rows than were asked for. Neither may
        // produce a partial page or an inferred ciphertext total, so both have to fail the whole request identically.
        var files = projectionThrows
            ? UnusableFileProjectionRepository.Throwing()
            : UnusableFileProjectionRepository.Incomplete();
        await using var fixture = new TestApiFactory();
        using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<ILogEventSink>(sink);
            services.AddSingleton<IShareMetadataRepository>(new SingleShareMetadataRepository(share));
            services.AddSingleton<IUploadedFileMetadataRepository>(files);
        }));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);

        var response = await client.GetAsync("/api/admin/shares");
        var body = await response.Content.ReadAsStringAsync();

        // Pins the failure to the batch projection rather than to some other stub member the endpoint's catch-all
        // would flatten into the same 500.
        files.ProjectionCalls.Should().Be(1);
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        JsonSerializer.Deserialize<OperationalErrorContract>(body, JsonOptions)!.Reason.Should().Be(OperationalErrorReasons.OperationFailed);
        body.Should().NotContain("provider-secret", "provider detail must never reach the caller")
            .And.NotContain(share.ShareId.ToString("D", CultureInfo.InvariantCulture));

        var audits = sink.Events
                         .Where(logEvent => Scalar(logEvent, "Operation") == "admin-share-list")
                         .ToArray();

        audits.Select(logEvent => Scalar(logEvent, "Outcome")).Should().Equal("failure");
        audits.Select(logEvent => Scalar(logEvent, "HttpStatus")).Should().Equal("500");
        audits.Should().OnlyContain(logEvent => logEvent.Exception == null);
        audits.Select(logEvent => logEvent.RenderMessage())
              .Should().OnlyContain(message => !message.Contains("provider-secret", StringComparison.Ordinal)
                                               && !message.Contains("80000000-0000-0000-0000-000000000001", StringComparison.Ordinal));
    }

    [Test]
    public async Task AdminShareInspect_ShouldAuthorizeBeforeBinding_AndReturnStableValidationAndNotFoundErrors()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();

        var unauthorized = await client.GetAsync("/api/admin/shares/not-a-guid?includeFilenames=True");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var invalidId = await client.GetAsync("/api/admin/shares/not-a-guid");
        var uppercaseBoolean = await client.GetAsync($"/api/admin/shares/{Guid.NewGuid():D}?includeFilenames=True");
        var numericBoolean = await client.GetAsync($"/api/admin/shares/{Guid.NewGuid():D}?includeFilenames=1");
        var repeatedBoolean = await client.GetAsync(
            $"/api/admin/shares/{Guid.NewGuid():D}?includeFilenames=true&includeFilenames=false");
        var explicitFalse = await client.GetAsync($"/api/admin/shares/{Guid.NewGuid():D}?includeFilenames=false");
        var notFound = await client.GetAsync($"/api/admin/shares/{Guid.NewGuid():D}");

        unauthorized.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await AssertOperationalReasonAsync(unauthorized, OperationalErrorReasons.Unauthorized);
        foreach (var invalid in new[]
                 {
                     invalidId,
                     uppercaseBoolean,
                     numericBoolean,
                     repeatedBoolean
                 })
        {
            invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            await AssertOperationalReasonAsync(invalid, OperationalErrorReasons.InvalidRequest);
        }

        notFound.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertOperationalReasonAsync(notFound, OperationalErrorReasons.NotFound);
        explicitFalse.StatusCode.Should().Be(HttpStatusCode.NotFound);
        await AssertOperationalReasonAsync(explicitFalse, OperationalErrorReasons.NotFound);
    }

    [Test]
    public async Task AdminShareInspect_ShouldRedactByDefault_AndOptInExplicitly()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var uploadedFiles = fixture.Services.GetRequiredService<IUploadedFileMetadataRepository>();
        var shares = fixture.Services.GetRequiredService<IShareMetadataRepository>();
        var fileId = await uploadedFiles.ReserveFileIdAsync(CancellationToken.None);
        var uploadedFile = new UploadedFileRecord(fileId,
                                                  "sensitive-blob-key",
                                                  "sensitive-upload-name.txt",
                                                  21,
                                                  42,
                                                  "application/octet-stream",
                                                  "v1",
                                                  "AES-256-GCM",
                                                  1024,
                                                  1,
                                                  "sensitive-kdf-salt",
                                                  "sensitive-plaintext-hash");
        (await uploadedFiles.TryClaimReservationAsync(fileId, CancellationToken.None)).Should().BeTrue();
        (await uploadedFiles.TryCompleteReservationAsync(uploadedFile, CancellationToken.None)).Should().BeTrue();
        var share = new ShareRecord(Guid.Parse("80000000-0000-0000-0000-000000000001"),
                                    "sensitive-share-token-hash",
                                    DateTimeOffset.Parse("2026-08-07T10:00:00Z"),
                                    DateTimeOffset.Parse("2026-08-08T10:00:00Z"),
                                    null,
                                    ShareCleanupState.Pending,
                                    false,
                                    null,
                                    [new ShareFileEntryRecord(fileId, "sensitive-original.txt", "sensitive-display.txt")]);
        await shares.CreateAsync(share, CancellationToken.None);

        var redactedResponse = await client.GetAsync($"/api/admin/shares/{share.ShareId:D}");
        var disclosedResponse = await client.GetAsync($"/api/admin/shares/{share.ShareId:D}?includeFilenames=true");
        var redacted = await redactedResponse.Content.ReadFromJsonAsync<ShareInspectionContract>();
        var disclosed = await disclosedResponse.Content.ReadFromJsonAsync<ShareInspectionContract>();

        redactedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        disclosedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        redacted.Should().NotBeNull();
        disclosed.Should().NotBeNull();
        redacted.Files.Should().ContainSingle();
        redacted.Files[0].OriginalFilename.Should().BeNull();
        redacted.Files[0].DisplayName.Should().BeNull();
        disclosed.Files[0].OriginalFilename.Should().Be("sensitive-original.txt");
        disclosed.Files[0].DisplayName.Should().Be("sensitive-display.txt");
    }

    [Test]
    public async Task AdminShareInspect_ShouldFailWholeRequest_WhenBatchFileProjectionIsUnusable([Values] Boolean projectionThrows)
    {
        var sink = new CapturingLogSink();
        var fileId = Guid.NewGuid();
        var listRecord = new ShareListRecord(Guid.Parse("80000000-0000-0000-0000-000000000001"),
                                             DateTimeOffset.Parse("2026-08-03T10:00:00Z"),
                                             DateTimeOffset.Parse("2026-08-04T10:00:00Z"),
                                             null,
                                             ShareCleanupState.Pending,
                                             null,
                                             [],
                                             [fileId]);
        var share = new ShareRecord(listRecord.ShareId,
                                    "sensitive-share-token-hash",
                                    listRecord.CreatedAtUtc,
                                    listRecord.ExpiresAtUtc,
                                    null,
                                    ShareCleanupState.Pending,
                                    false,
                                    null,
                                    [new ShareFileEntryRecord(fileId, "sensitive-original.txt", "sensitive-display.txt")]);

        // A projection that simply omits rows is a legitimate `missing` degradation for inspection, so the non-throwing arm
        // has to be one the service cannot reconcile at all rather than one that merely returns too few rows.
        var files = projectionThrows
            ? UnusableFileProjectionRepository.Throwing()
            : UnusableFileProjectionRepository.Duplicating();
        await using var fixture = new TestApiFactory();
        using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<ILogEventSink>(sink);
            services.AddSingleton<IShareMetadataRepository>(new SingleShareMetadataRepository(listRecord, share));
            services.AddSingleton<IUploadedFileMetadataRepository>(files);
        }));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);

        // Opting into filename disclosure proves the failure path neither discloses filenames nor loses the audit flag.
        var response = await client.GetAsync($"/api/admin/shares/{share.ShareId:D}?includeFilenames=true");
        var body = await response.Content.ReadAsStringAsync();

        files.ProjectionCalls.Should().Be(1);
        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        JsonSerializer.Deserialize<OperationalErrorContract>(body, JsonOptions)!.Reason.Should().Be(OperationalErrorReasons.OperationFailed);
        body.Should().NotContain("provider-secret", "provider detail must never reach the caller")
            .And.NotContain("sensitive-original.txt")
            .And.NotContain("sensitive-display.txt")
            .And.NotContain("sensitive-share-token-hash")
            .And.NotContain(share.ShareId.ToString("D", CultureInfo.InvariantCulture));

        var audits = sink.Events
                         .Where(logEvent => Scalar(logEvent, "Operation") == "admin-share-inspect")
                         .ToArray();

        audits.Select(logEvent => Scalar(logEvent, "Outcome")).Should().Equal("failure");
        audits.Select(logEvent => Scalar(logEvent, "HttpStatus")).Should().Equal("500");

        // The disclosure Boolean is the only property inspection adds, and a failed request must still record it.
        audits.Select(logEvent => Scalar(logEvent, "FilenamesIncluded")).Should().Equal("True");
        audits.Should().OnlyContain(logEvent => logEvent.Exception == null);
        audits.Select(logEvent => logEvent.RenderMessage())
              .Should().OnlyContain(message => !message.Contains("provider-secret", StringComparison.Ordinal)
                                               && !message.Contains("sensitive-original.txt", StringComparison.Ordinal)
                                               && !message.Contains("80000000-0000-0000-0000-000000000001", StringComparison.Ordinal));
    }

    [Test]
    public async Task UploadCapabilitiesRoute_ShouldExposeEffectiveMaximumFilePayloadSize()
    {
        var uploadMaxBytes = UploadLimitCalculator.MultipartEnvelopeAllowanceBytes + 1234;
        await using var fixture = new TestApiFactory(uploadMaxBytes: uploadMaxBytes);
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);

        var response = await client.GetAsync("/api/uploads/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;
        root.GetProperty("maxUploadBodyBytes").GetInt64().Should().Be(uploadMaxBytes);
        root.GetProperty("multipartEnvelopeAllowanceBytes").GetInt64().Should().Be(UploadLimitCalculator.MultipartEnvelopeAllowanceBytes);
        root.GetProperty("maxFilePayloadBytes").GetInt64().Should().Be(1234);
    }

    [Test]
    public async Task UploadCapabilitiesRoute_ShouldRequireValidAdminBearerToken()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();

        var noAuthResponse = await client.GetAsync("/api/uploads/capabilities");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        var wrongTokenResponse = await client.GetAsync("/api/uploads/capabilities");

        noAuthResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        wrongTokenResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task Startup_ShouldCreateConfiguredMetadataAndStorageDirectories()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();

        _ = await client.GetAsync("/health/live");

        Directory.Exists(Path.GetDirectoryName(fixture.MetadataDatabasePath)).Should().BeTrue();
        Directory.Exists(fixture.LocalStorageRoot).Should().BeTrue();
    }

    [Test]
    public async Task BootstrapToken_ShouldBeStoredAsProtectedHash()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);

        _ = await client.GetAsync("/api/admin/management/ping");

        using var database = new LiteDatabase(fixture.MetadataDatabasePath);
        var credentials = database.GetCollection<AdminTokenCredentialDocument>("admin_tokens");
        var credential = credentials.FindById(1);

        credential.Should().NotBeNull();
        credential.TokenHashBase64.Should().NotBe(fixture.BootstrapToken);
        credential.SaltBase64.Should().NotBeNullOrWhiteSpace();
        credential.Iterations.Should().BeGreaterThan(0);
    }

    [Test]
    public async Task ManagementEndpoint_ShouldNotBeMapped_WhenAdminOperationsExposureIsDisabled()
    {
        await using var fixture = new TestApiFactory(false);
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);

        var response = await client.GetAsync("/api/admin/management/ping");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        fixture.Services.GetService<AdminTokenService>().Should().BeNull();
    }

    [Test]
    public async Task ManagementEndpoint_ShouldReturn401_ForWrongBearerToken()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "definitely-not-the-right-token");

        var response = await client.GetAsync("/api/admin/management/ping");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task LegacyAdminUploadAndShareCreationRoutes_ShouldNotBeMapped()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);

        var responses = new[]
        {
            await client.GetAsync("/api/admin/uploads/capabilities"),
            await client.PostAsync("/api/admin/uploads/reservations", null),
            await client.PostAsync("/api/admin/uploads", null),
            await client.GetAsync($"/api/admin/uploads/{Guid.NewGuid()}"),
            await client.PostAsync("/api/admin/shares", null)
        };

        responses[..^1].Should().OnlyContain(response => response.StatusCode == HttpStatusCode.NotFound);
        responses[^1].StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed,
                                             "GET /api/admin/shares now exists while legacy POST /api/admin/shares remains unavailable");
    }

    [Test]
    public async Task ShareRoute_ShouldRequireValidUploadOrAdminBearerToken()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var request = CreateValidShareRequest(fileId, false);
        client.DefaultRequestHeaders.Authorization = null;

        var noAuthResponse = await client.PostAsJsonAsync("/api/shares", request);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        var wrongTokenResponse = await client.PostAsJsonAsync("/api/shares", request);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var validTokenResponse = await client.PostAsJsonAsync("/api/shares", request);

        noAuthResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        wrongTokenResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        validTokenResponse.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Test]
    public async Task ShareRoute_ShouldPersistHashedTokensAndNeverReturnHashes()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var request = CreateValidShareRequest(fileId, true);

        var response = await client.PostAsJsonAsync("/api/shares", request);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var responsePayload = await response.Content.ReadAsStringAsync();
        var createShareResult = JsonSerializer.Deserialize<CreateShareResult>(responsePayload, JsonOptions);
        createShareResult.Should().NotBeNull();
        createShareResult.ShareToken.Should().NotBeNullOrWhiteSpace();
        createShareResult.DownloadBearerToken.Should().NotBeNullOrWhiteSpace();

        using var responseDocument = JsonDocument.Parse(responsePayload);
        responseDocument.RootElement.TryGetProperty("shareTokenHashBase64", out _).Should().BeFalse();
        responseDocument.RootElement.TryGetProperty("downloadBearerTokenHashBase64", out _).Should().BeFalse();

        var repository = fixture.Services.GetRequiredService<IShareMetadataRepository>();
        var storedShare = await repository.GetAsync(createShareResult.ShareId, CancellationToken.None);
        storedShare.Should().NotBeNull();
        storedShare.ShareTokenHashBase64.Should().NotBe(createShareResult.ShareToken);
        storedShare.DownloadBearerToken.Should().NotBeNull();
        storedShare.DownloadBearerToken.TokenHashBase64.Should().NotBe(createShareResult.DownloadBearerToken);
        storedShare.ExpiresAtUtc.Should().BeCloseTo(request.ExpiresAtUtc, TimeSpan.FromSeconds(1));
        storedShare.RevokedAtUtc.Should().BeNull();
        storedShare.CleanupState.Should().Be(ShareCleanupState.Pending);
        storedShare.DirectHttpEnabled.Should().BeFalse();
        storedShare.Files.Should().ContainSingle();
        storedShare.Files[0].FileId.Should().Be(fileId);
        storedShare.Files[0].DisplayName.Should().Be("renamed.bin");
    }

    [Test]
    public async Task ShareRoute_ShouldReturn400_ForInvalidRequests()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);

        var duplicateFileResponse = await client.PostAsJsonAsync("/api/shares", new CreateShareRequest(DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                                                                                                       [new CreateShareFileRequest(fileId), new CreateShareFileRequest(fileId)],
                                                                                                       GenerateDownloadBearerToken: false));
        var missingFileResponse =
            await client.PostAsJsonAsync("/api/shares", CreateValidShareRequest(Guid.NewGuid(), false));
        var invalidModeResponse = await client.PostAsJsonAsync("/api/shares", new CreateShareRequest(DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                                                                                                     [new CreateShareFileRequest(fileId)],
                                                                                                     true,
                                                                                                     true,
                                                                                                     DateTimeOffset.Parse("2026-05-30T00:00:00Z")));
        var missingTokenSetupResponse = await client.PostAsJsonAsync("/api/shares", new CreateShareRequest(DateTimeOffset.Parse("2026-06-01T00:00:00Z"),
                                                                                                           [new CreateShareFileRequest(fileId)]));

        duplicateFileResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missingFileResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        invalidModeResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missingTokenSetupResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await invalidModeResponse.Content.ReadAsStringAsync()).Should().Be("""{"error":"Invalid share request."}""");
    }

    [Test]
    public async Task ShareRevokeRoute_ShouldRequireValidAdminBearerToken()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));
        client.DefaultRequestHeaders.Authorization = null;

        var noAuthResponse = await client.PostAsync($"/api/admin/shares/{share.ShareId}/revoke", null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        var wrongTokenResponse = await client.PostAsync($"/api/admin/shares/{share.ShareId}/revoke", null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var validTokenResponse = await client.PostAsync($"/api/admin/shares/{share.ShareId}/revoke", null);

        noAuthResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        wrongTokenResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        validTokenResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Test]
    public async Task ShareRevokeRoute_ShouldPersistRevokedAtUtc_WithoutReturningSecrets()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, true));

        var response = await RevokeShareAsync(client, fixture.BootstrapToken, share.ShareId);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
        response.Headers.Location.Should().BeNull();

        var repository = fixture.Services.GetRequiredService<IShareMetadataRepository>();
        var storedShare = await repository.GetAsync(share.ShareId, CancellationToken.None);
        storedShare.Should().NotBeNull();
        storedShare.RevokedAtUtc.Should().NotBeNull();
        storedShare.ShareTokenHashBase64.Should().NotBe(share.ShareToken);
        storedShare.DownloadBearerToken.Should().NotBeNull();
        storedShare.DownloadBearerToken.TokenHashBase64.Should().NotBe(share.DownloadBearerToken);
    }

    [Test]
    public async Task ShareRevokeRoute_ShouldBeIdempotent_WhenShareIsAlreadyRevoked()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));
        var repository = fixture.Services.GetRequiredService<IShareMetadataRepository>();

        var firstResponse = await RevokeShareAsync(client, fixture.BootstrapToken, share.ShareId);
        var firstStoredShare = await repository.GetAsync(share.ShareId, CancellationToken.None);
        firstStoredShare!.RevokedAtUtc.Should().NotBeNull();
        var firstRevokedAt = firstStoredShare.RevokedAtUtc.Value;

        // Wait until the wall clock has strictly advanced past the first revocation timestamp so that a
        // regression which overwrites RevokedAtUtc would necessarily record a later value (and fail below),
        // rather than slipping through when both calls land in the same clock tick.
        while (DateTimeOffset.UtcNow <= firstRevokedAt)
        {
            await Task.Delay(1);
        }

        var secondResponse = await RevokeShareAsync(client, fixture.BootstrapToken, share.ShareId);
        var secondStoredShare = await repository.GetAsync(share.ShareId, CancellationToken.None);

        firstResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
        secondResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
        firstStoredShare.Should().NotBeNull();
        secondStoredShare.Should().NotBeNull();
        firstStoredShare.RevokedAtUtc.Should().NotBeNull();
        secondStoredShare.RevokedAtUtc.Should().Be(firstStoredShare.RevokedAtUtc);
    }

    [Test]
    public async Task ShareRevokeRoute_ShouldReturn404_WhenShareIdIsUnknown()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);

        var response = await client.PostAsync($"/api/admin/shares/{Guid.NewGuid()}/revoke", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task ShareRevokeRoute_ShouldNotBeMapped_WhenAdminOperationsExposureIsDisabled()
    {
        await using var fixture = new TestApiFactory(false);
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);

        var response = await client.PostAsync($"/api/admin/shares/{Guid.NewGuid()}/revoke", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task ShareCleanupRoute_ShouldRequireValidAdminBearerToken()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();

        var noAuthResponse = await client.PostAsync("/api/admin/shares/cleanup", null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        var wrongTokenResponse = await client.PostAsync("/api/admin/shares/cleanup", null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var validTokenResponse = await client.PostAsync("/api/admin/shares/cleanup", null);

        noAuthResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        wrongTokenResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        validTokenResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Test]
    public async Task ShareCleanupRoute_ShouldCleanupExpiredShareAndReturnSummaryCounts()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(fileId,
                                                                   false,
                                                                   expiresAtUtc: DateTimeOffset.UtcNow.AddDays(-1)));

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var response = await client.PostAsync("/api/admin/shares/cleanup", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = JsonSerializer.Deserialize<ShareCleanupResult>(await response.Content.ReadAsStringAsync(), JsonOptions);
        result.Should().Be(new ShareCleanupResult(1, 1, 1, 0, 0));

        var repository = fixture.Services.GetRequiredService<IShareMetadataRepository>();
        (await repository.GetAsync(share.ShareId, CancellationToken.None)).Should().BeNull();
        var uploads = fixture.Services.GetRequiredService<IUploadedFileMetadataRepository>();
        (await uploads.GetAsync(fileId, CancellationToken.None)).Should().BeNull();
        Directory.EnumerateFiles(fixture.LocalStorageRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Test]
    public async Task ShareCleanupRoute_ShouldNotBeMapped_WhenAdminOperationsExposureIsDisabled()
    {
        await using var fixture = new TestApiFactory(false);
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);

        var response = await client.PostAsync("/api/admin/shares/cleanup", null);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task UploadRoute_ShouldRejectReuseWhenFilesystemCleanupFails(Boolean duringSave)
    {
        await using var fixture = new TestApiFactory();
        var options = new ShadowDropOptions
        {
            Storage = new StorageOptions
            {
                LocalRoot = fixture.LocalStorageRoot
            }
        };
        var localLogs = new FakeLogger<LocalBlobStorage>();
        var serviceLogs = new FakeLogger<UploadPersistenceService>();
        var failure = new IOException("source failure");
        var denied = new UnauthorizedAccessException("removal denied");
        var timeout = new TimeoutException("delete reply lost");
        var local = new LocalBlobStorage(options, localLogs, _ => throw denied, Directory.Delete);
        var pending = new TaskCompletionSource<UploadCompensationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var storage = new InterceptingBlobStorage(local)
        {
            Compensation = _ =>
            {
                dispatched.SetResult();
                return pending.Task;
            }
        };
        await using var app = fixture.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton<IBlobStorage>(storage)));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var id = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        var service = new UploadPersistenceService(storage, app.Services.GetRequiredService<IUploadedFileMetadataRepository>(), serviceLogs);
        var request = new UploadPersistenceRequest(id, "file.bin", 128, 160, null, "v1", "aes", 64, 2, "salt", null);
        var upload = service.PersistAsync(request, duringSave ? new BrokenUpload(failure) : new MemoryStream([1]), CancellationToken.None);
        Func<Task> wait = () => upload;
        if (duringSave)
        {
            (await wait.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
            localLogs.Collector.GetSnapshot().Should().Contain(entry => entry.Exception == denied && entry.Level == LogLevel.Error
                                                                                                  && entry.Message.Contains(id.ToString()) &&
                                                                                                  entry.Message.Contains(id.ToString("N")));
        }
        else
        {
            await dispatched.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var concurrent = await client.PostAsync("/api/uploads", CreateUploadForReservation(id));
            concurrent.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            storage.SaveCount.Should().Be(1);
            pending.SetException(timeout);
            var rejection = (await wait.Should().ThrowAsync<UploadValidationException>()).Which;
            serviceLogs.Collector.GetSnapshot().Should().Contain(entry => entry.Exception == rejection)
                       .And.Contain(entry => entry.Exception == timeout && entry.Level == LogLevel.Error);
        }

        using var retry = await client.PostAsync("/api/uploads", CreateUploadForReservation(id));
        retry.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        storage.SaveCount.Should().Be(1);
        var fresh = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        using var next = await client.PostAsync("/api/uploads", CreateUploadForReservation(fresh));
        next.StatusCode.Should().Be(HttpStatusCode.Created);
        storage.SaveCount.Should().Be(2);
    }

    [Test]
    public async Task UploadRoute_ShouldRequireValidUploadOrAdminBearerToken()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        var validFileId = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        using var validRequestContent = CreateValidUploadContent(CreateValidMetadataPayload(validFileId));

        var noAuthFileId = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        var noAuthResponse = await client.PostAsync("/api/uploads", CreateValidUploadContent(CreateValidMetadataPayload(noAuthFileId)));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        var wrongTokenFileId = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        var wrongTokenResponse = await client.PostAsync("/api/uploads", CreateValidUploadContent(CreateValidMetadataPayload(wrongTokenFileId)));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var validTokenResponse = await client.PostAsync("/api/uploads", validRequestContent);

        noAuthResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        wrongTokenResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        validTokenResponse.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Test]
    public async Task UploadReservationRoute_ShouldRequireValidUploadOrAdminBearerToken_AndReturnServerIssuedFileId()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();

        var noAuthResponse = await client.PostAsync("/api/uploads/reservations", null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        var wrongTokenResponse = await client.PostAsync("/api/uploads/reservations", null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var validTokenResponse = await client.PostAsync("/api/uploads/reservations", null);

        noAuthResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        wrongTokenResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        validTokenResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var reservation = JsonSerializer.Deserialize<UploadReservationResult>(await validTokenResponse.Content.ReadAsStringAsync(), JsonOptions);
        reservation.Should().NotBeNull();
        reservation.FileId.Should().NotBe(Guid.Empty);
    }

    [Test]
    public async Task UploadRoute_ShouldPersistEncryptedBlobAndMetadata()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var reservedFileId = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        using var requestContent = CreateValidUploadContent(CreateValidMetadataPayload(reservedFileId));

        var response = await client.PostAsync("/api/uploads", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var responsePayload = await response.Content.ReadAsStringAsync();
        var uploadResult = JsonSerializer.Deserialize<UploadResult>(responsePayload, JsonOptions);
        uploadResult.Should().NotBeNull();
        uploadResult.FileId.Should().Be(reservedFileId);
        using var uploadResponseDocument = JsonDocument.Parse(responsePayload);
        uploadResponseDocument.RootElement.TryGetProperty("kdfSaltBase64", out _).Should().BeFalse();
        uploadResponseDocument.RootElement.TryGetProperty("plaintextSha256", out _).Should().BeFalse();
        uploadResponseDocument.RootElement.TryGetProperty("blobKey", out _).Should().BeFalse();
        uploadResponseDocument.RootElement.TryGetProperty("originalFileName", out _).Should().BeFalse();
        uploadResponseDocument.RootElement.TryGetProperty("contentType", out _).Should().BeFalse();

        var repository = fixture.Services.GetRequiredService<IUploadedFileMetadataRepository>();
        var storedRecord = await repository.GetAsync(uploadResult.FileId, CancellationToken.None);
        storedRecord.Should().NotBeNull();
        storedRecord.FileId.Should().Be(reservedFileId);
        storedRecord.OriginalFileName.Should().Be("cipher.bin");
        storedRecord.ContentType.Should().Be("application/octet-stream");

        var blobPath = Path.Combine(fixture.LocalStorageRoot, storedRecord.BlobKey);
        File.Exists(blobPath).Should().BeTrue();
        var blobContent = await File.ReadAllBytesAsync(blobPath);
        blobContent.Should().Equal(CreateCiphertext());

        var metadataResponse = await client.GetAsync($"/api/uploads/{uploadResult.FileId}");
        metadataResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(blobPath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(fixture.MetadataDatabasePath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Test]
    public async Task UploadRoute_ShouldReturn400_AndNotPersist_WhenEncryptedLengthIsInconsistent()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        using var requestContent = CreateValidUploadContent(CreateValidMetadataPayload(encryptedLength: CreateCiphertext().LongLength + 1));

        var response = await client.PostAsync("/api/uploads", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Invalid upload request.");
        Directory.EnumerateFiles(fixture.LocalStorageRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Test]
    public async Task UploadRoute_ShouldReturn413_AndNotPersist_WhenRequestBodyExceedsConfiguredLimit()
    {
        var uploadMaxBytes = UploadLimitCalculator.MultipartEnvelopeAllowanceBytes + 128;
        await using var fixture = new TestApiFactory(uploadMaxBytes: uploadMaxBytes);
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var reservedFileId = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        var oversizedCiphertext = new Byte[uploadMaxBytes + 1024];
        using var requestContent = CreateValidUploadContent(CreateValidMetadataPayload(reservedFileId), oversizedCiphertext);

        var response = await client.PostAsync("/api/uploads", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"error":"Upload payload too large."}""");
        Directory.EnumerateFiles(fixture.LocalStorageRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Test]
    public async Task UploadRoute_ShouldReturn400_ForNonMultipartRequests()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        using var requestContent = JsonContent.Create(new
        {
            anything = "nope"
        });

        var response = await client.PostAsync("/api/uploads", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"error":"Invalid upload request."}""");
    }

    [Test]
    public async Task UploadRoute_ShouldReturn400_WhenMetadataPartUsesWrongContentType()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        using var requestContent = CreateValidUploadContent(metadataContentType: "text/plain");

        var response = await client.PostAsync("/api/uploads", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"error":"Invalid upload request."}""");
    }

    [Test]
    public async Task UploadRoute_ShouldReturn400_WhenChunkMetadataIsInconsistent()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        using var requestContent = CreateValidUploadContent(CreateValidMetadataPayload() with
        {
            ChunkCount = 3
        });

        var response = await client.PostAsync("/api/uploads", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"error":"Invalid upload request."}""");
        Directory.EnumerateFiles(fixture.LocalStorageRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Test]
    public async Task UploadRoute_ShouldReturn400_AndNotPersist_WhenFileIdWasNotReserved()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        using var requestContent = CreateValidUploadContent(CreateValidMetadataPayload(Guid.NewGuid()));

        var response = await client.PostAsync("/api/uploads", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"error":"Invalid upload request."}""");
        Directory.EnumerateFiles(fixture.LocalStorageRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Test]
    public async Task UploadRoute_ShouldReturn400_AndNotPersist_WhenFileIdReservationExpired()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var reservedFileId = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        ExpireReservation(fixture.MetadataDatabasePath, reservedFileId);
        using var requestContent = CreateValidUploadContent(CreateValidMetadataPayload(reservedFileId));

        var response = await client.PostAsync("/api/uploads", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"error":"Invalid upload request."}""");
        Directory.EnumerateFiles(fixture.LocalStorageRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
        using var verificationDatabase = new LiteDatabase(fixture.MetadataDatabasePath);
        ((Object?)verificationDatabase.GetCollection("uploaded_files").FindById(reservedFileId)).Should().BeNull();
    }

    [Test]
    public async Task UploadRoute_ShouldReturn400_AndPreserveExistingBlob_WhenCompletedFileIdIsReused()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        var reservedFileId = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        using var initialRequest = CreateValidUploadContent(CreateValidMetadataPayload(reservedFileId));

        var initialResponse = await client.PostAsync("/api/uploads", initialRequest);
        initialResponse.StatusCode.Should().Be(HttpStatusCode.Created);

        var repository = fixture.Services.GetRequiredService<IUploadedFileMetadataRepository>();
        var storedRecord = await repository.GetAsync(reservedFileId, CancellationToken.None);
        storedRecord.Should().NotBeNull();
        var blobPath = Path.Combine(fixture.LocalStorageRoot, storedRecord.BlobKey);
        var originalBlob = await File.ReadAllBytesAsync(blobPath);

        using var duplicateRequest = CreateValidUploadContent(CreateValidMetadataPayload(reservedFileId),
        [
            1,
            2,
            3,
            4,
            5,
            6,
            7,
            8
        ]);

        var duplicateResponse = await client.PostAsync("/api/uploads", duplicateRequest);

        duplicateResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await duplicateResponse.Content.ReadAsStringAsync()).Should().Be("""{"error":"Invalid upload request."}""");
        (await File.ReadAllBytesAsync(blobPath)).Should().Equal(originalBlob);
    }

    [Test]
    public async Task UploadRoute_ShouldReturn400_WhenMultipartEnvelopeContainsUnexpectedSections()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        using var requestContent = CreateValidUploadContent(includeUnexpectedSection: true);

        var response = await client.PostAsync("/api/uploads", requestContent);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Be("""{"error":"Invalid upload request."}""");
        Directory.EnumerateFiles(fixture.LocalStorageRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    [Test]
    public async Task UploadRoute_ShouldProcessMoreThanThreeValidRequestsFromTheSameClient()
    {
        await using var fixture = new TestApiFactory();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var reservedFileId = await ReserveFileIdAsync(client, fixture.BootstrapToken);
            using var request = CreateValidUploadContent(CreateValidMetadataPayload(reservedFileId));
            var response = await client.PostAsync("/api/uploads", request);

            response.StatusCode.Should().Be(HttpStatusCode.Created);
        }
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldStreamEncryptedFile_WithHeaders_ForCliMode()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}?mode=cli");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be(DownloadHeaderConstants.CliDownloadContentType);
        response.Headers.CacheControl.Should().BeNull();
        response.Headers.AcceptRanges.Should().BeEmpty();
        response.Headers.GetValues(DownloadHeaderConstants.FileNameHeaderName).Should().ContainSingle("renamed.bin");
        response.Headers.GetValues(DownloadHeaderConstants.FileContentTypeHeaderName).Should().ContainSingle("application%2Foctet-stream");
        response.Headers.GetValues(DownloadHeaderConstants.ModeHeaderName).Should().ContainSingle("cli");
        response.Headers.GetValues(DownloadHeaderConstants.FirstChunkIndexHeaderName).Should().ContainSingle("0");
        response.Headers.GetValues(DownloadHeaderConstants.LastChunkIndexHeaderName).Should().ContainSingle("1");
        response.Headers.GetValues(DownloadHeaderConstants.PlaintextRangeStartHeaderName).Should().ContainSingle("0");
        response.Headers.GetValues(DownloadHeaderConstants.PlaintextRangeEndHeaderName).Should().ContainSingle("128");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(CreateCiphertext());
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturnManifestWithNoStoreCacheControl()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));

        var response = await client.GetAsync($"/d/{share.ShareToken}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl.NoStore.Should().BeTrue();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
        var manifest = await response.Content.ReadFromJsonAsync<ShareManifestContract>(JsonOptions);
        manifest.Should().NotBeNull();
        manifest.Files.Should().ContainSingle();
        var manifestFile = manifest.Files.Single();
        manifestFile.FileId.Should().Be(fileId.ToString());
        manifestFile.FileName.Should().Be("renamed.bin");
        manifestFile.Length.Should().Be(128);
        manifestFile.ChunkSize.Should().Be(64);
        manifestFile.ChunkCount.Should().Be(2);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldFallbackToOctetStream_WhenStoredContentTypeIsMalformed()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        OverwriteStoredUploadContentType(fixture.MetadataDatabasePath, fileId, "not/a valid media type");
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}?mode=cli");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType.Should().NotBeNull();
        response.Content.Headers.ContentType.MediaType.Should().Be(DownloadHeaderConstants.CliDownloadContentType);
        response.Headers.GetValues(DownloadHeaderConstants.FileContentTypeHeaderName).Should().ContainSingle("application%2Foctet-stream");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(CreateCiphertext());
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn401_WhenShareIsExpired()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(fileId,
                                                                   false,
                                                                   expiresAtUtc: DateTimeOffset.UtcNow.AddMinutes(-5)));

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}?mode=cli");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn401_WhenShareIsRevoked()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));
        _ = await RevokeShareAsync(client, fixture.BootstrapToken, share.ShareId);

        var manifestResponse = await client.GetAsync($"/d/{share.ShareToken}");
        var downloadResponse = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}?mode=cli");

        manifestResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        downloadResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldRejectRangeRequestWithoutPartialHeaders_WhenShareTokenIsInvalid()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        using var request = CreateByteRangeRequest($"/d/{Guid.NewGuid():N}/files/{fileId}", 0, 31);

        var response = await client.SendAsync(request);

        await AssertNonPartialErrorResponseAsync(response, HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldRejectRangeRequestWithoutPartialHeaders_WhenShareIsExpired()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(fileId,
                                                                   false,
                                                                   expiresAtUtc: DateTimeOffset.UtcNow.AddMinutes(-5)));
        using var request = CreateByteRangeRequest($"/d/{share.ShareToken}/files/{fileId}", 0, 31);

        var response = await client.SendAsync(request);

        await AssertNonPartialErrorResponseAsync(response, HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn403_WhenRequiredDownloadBearerTokenIsMissing()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, true));
        client.DefaultRequestHeaders.Authorization.Should().BeNull();

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldRejectRangeRequestWithoutPartialHeaders_WhenDownloadBearerTokenIsMissing()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, true));
        using var request = CreateByteRangeRequest($"/d/{share.ShareToken}/files/{fileId}", 0, 31);

        var response = await client.SendAsync(request);

        await AssertNonPartialErrorResponseAsync(response, HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldIgnoreBearerTokenQueryParameter()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, true));
        client.DefaultRequestHeaders.Authorization.Should().BeNull();

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}?access_token={share.DownloadBearerToken}");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldAcceptRequiredDownloadBearerToken_FromAuthorizationHeader()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, true));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/d/{share.ShareToken}/files/{fileId}?mode=cli");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", share.DownloadBearerToken);

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.GetValues(DownloadHeaderConstants.ModeHeaderName).Should().ContainSingle("cli");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(CreateCiphertext());
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldRejectLegacyPlaintextRangeQueryParameters_WhenCliModeIsRequested()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}?mode=cli&plaintextStart=64&plaintextEndExclusive=120");

        await AssertNonPartialErrorResponseAsync(response, HttpStatusCode.BadRequest, """{"error":"Invalid download request."}""");
        response.Headers.Contains(DownloadHeaderConstants.FirstChunkIndexHeaderName).Should().BeFalse();
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturnBinaryCliContract_WhenCliModeIsRequestedWithoutRange()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}?mode=cli");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType.Should().NotBeNull();
        response.Content.Headers.ContentType.MediaType.Should().Be(DownloadHeaderConstants.CliDownloadContentType);
        response.Headers.AcceptRanges.Should().BeEmpty();
        response.Content.Headers.ContentRange.Should().BeNull();
        response.Headers.GetValues(DownloadHeaderConstants.FileNameHeaderName).Should().ContainSingle("renamed.bin");
        response.Headers.GetValues(DownloadHeaderConstants.FileContentTypeHeaderName).Should().ContainSingle("application%2Foctet-stream");
        response.Headers.GetValues(DownloadHeaderConstants.FirstChunkIndexHeaderName).Should().ContainSingle("0");
        response.Headers.GetValues(DownloadHeaderConstants.LastChunkIndexHeaderName).Should().ContainSingle("1");
        response.Headers.GetValues(DownloadHeaderConstants.PlaintextRangeStartHeaderName).Should().ContainSingle("0");
        response.Headers.GetValues(DownloadHeaderConstants.PlaintextRangeEndHeaderName).Should().ContainSingle("128");
        response.Headers.GetValues(DownloadHeaderConstants.TotalPlaintextSizeHeaderName).Should().ContainSingle("128");
        response.Headers.GetValues(DownloadHeaderConstants.ChunkSizeHeaderName).Should().ContainSingle("64");
        response.Headers.GetValues(DownloadHeaderConstants.FinalChunkPlaintextLengthHeaderName).Should().ContainSingle("64");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(CreateCiphertext());
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturnBinaryCliContract_WhenCliModeAndByteRangeHeaderAreProvided()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));
        using var request = CreateByteRangeRequest($"/d/{share.ShareToken}/files/{fileId}?mode=cli", 64, 119);

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be(DownloadHeaderConstants.CliDownloadContentType);
        response.Headers.AcceptRanges.Should().BeEmpty();
        response.Content.Headers.ContentRange.Should().BeNull();
        response.Headers.GetValues(DownloadHeaderConstants.FirstChunkIndexHeaderName).Should().ContainSingle("1");
        response.Headers.GetValues(DownloadHeaderConstants.LastChunkIndexHeaderName).Should().ContainSingle("1");
        response.Headers.GetValues(DownloadHeaderConstants.PlaintextRangeStartHeaderName).Should().ContainSingle("64");
        response.Headers.GetValues(DownloadHeaderConstants.PlaintextRangeEndHeaderName).Should().ContainSingle("120");
        response.Headers.GetValues(DownloadHeaderConstants.TotalPlaintextSizeHeaderName).Should().ContainSingle("128");
        response.Headers.GetValues(DownloadHeaderConstants.ChunkSizeHeaderName).Should().ContainSingle("64");
        response.Headers.GetValues(DownloadHeaderConstants.FinalChunkPlaintextLengthHeaderName).Should().ContainSingle("64");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(CreateCiphertext().Skip(80).Take(80));
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldEmitCliNumericHeadersUsingInvariantCulture()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var reservedFileId = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        var ciphertext = Enumerable.Range(0, 128).Select(static value => (Byte)value).ToArray();
        var uploadMetadata = CreateValidMetadataPayload(reservedFileId,
                                                        plaintextLength: 96,
                                                        encryptedLength: ciphertext.LongLength,
                                                        chunkSize: 64,
                                                        chunkCount: 2);
        var previousAuthorization = client.DefaultRequestHeaders.Authorization;
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;

        try
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            CultureInfo.CurrentUICulture = new CultureInfo("ar-SA");

            using (var requestContent = CreateValidUploadContent(uploadMetadata, ciphertext))
            {
                var uploadResponse = await client.PostAsync("/api/uploads", requestContent);
                uploadResponse.StatusCode.Should().Be(HttpStatusCode.Created);
            }

            var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(reservedFileId, false));

            var response = await client.GetAsync($"/d/{share.ShareToken}/files/{reservedFileId}?mode=cli");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.GetValues(DownloadHeaderConstants.FirstChunkIndexHeaderName).Should().ContainSingle("0");
            response.Headers.GetValues(DownloadHeaderConstants.LastChunkIndexHeaderName).Should().ContainSingle("1");
            response.Headers.GetValues(DownloadHeaderConstants.PlaintextRangeStartHeaderName).Should().ContainSingle("0");
            response.Headers.GetValues(DownloadHeaderConstants.PlaintextRangeEndHeaderName).Should().ContainSingle("96");
            response.Headers.GetValues(DownloadHeaderConstants.TotalPlaintextSizeHeaderName).Should().ContainSingle("96");
            response.Headers.GetValues(DownloadHeaderConstants.ChunkSizeHeaderName).Should().ContainSingle("64");
            response.Headers.GetValues(DownloadHeaderConstants.FinalChunkPlaintextLengthHeaderName).Should().ContainSingle("32");
        }
        finally
        {
            client.DefaultRequestHeaders.Authorization = previousAuthorization;
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldRoundTripCliDownloadSession_EndToEnd()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(directHttpFixture.FileId, false));
        var payload = CreateDirectHttpPayload(directHttpFixture.FileId);
        using var shareSecret = ShareSecret.FromBytes(Convert.FromBase64String(payload.KeyMaterialBase64));
        await using var destination = new MemoryStream();
        using var session = new CliDownloadSession(client,
                                                   new Uri(fixture.BaseAddress, $"/d/{share.ShareToken}/files/{directHttpFixture.FileId}"),
                                                   destination,
                                                   shareSecret,
                                                   new FileEncryptionContext(directHttpFixture.FileId, Convert.FromBase64String(payload.KdfSaltBase64)));

        await session.DownloadAsync(CancellationToken.None);

        destination.ToArray().Should().Equal(payload.Plaintext);
        session.DurablePlaintextLength.Should().Be(payload.Plaintext.LongLength);
        session.TotalPlaintextSize.Should().Be(payload.Plaintext.LongLength);
    }

    [TestCase("bytes=64-")]
    [TestCase("bytes=-64")]
    [TestCase("bytes=64-80,96-112")]
    public async Task PublicDownloadEndpoint_ShouldRejectUnsupportedCliRangeShapes(String rangeHeaderValue)
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));
        using var request = CreateRawRangeRequest($"/d/{share.ShareToken}/files/{fileId}?mode=cli", rangeHeaderValue);

        var response = await client.SendAsync(request);

        await AssertNonPartialErrorResponseAsync(response, HttpStatusCode.BadRequest, """{"error":"Invalid download request."}""");
        response.Headers.Contains(DownloadHeaderConstants.FirstChunkIndexHeaderName).Should().BeFalse();
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn416WithoutCliMetadata_WhenCliModeRangeIsUnsatisfiable()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));
        using var request = CreateByteRangeRequest($"/d/{share.ShareToken}/files/{fileId}?mode=cli", 1024, 2048);

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.RequestedRangeNotSatisfiable);
        response.Headers.AcceptRanges.Should().BeEmpty();
        response.Content.Headers.ContentRange.Should().BeNull();
        response.Content.Headers.ContentLength.Should().Be(0);
        response.Content.Headers.ContentType.Should().BeNull();
        response.Headers.Contains(DownloadHeaderConstants.ModeHeaderName).Should().BeFalse();
        response.Headers.Contains(DownloadHeaderConstants.FileNameHeaderName).Should().BeFalse();
        response.Headers.Contains(DownloadHeaderConstants.FileContentTypeHeaderName).Should().BeFalse();
        response.Headers.Contains(DownloadHeaderConstants.FirstChunkIndexHeaderName).Should().BeFalse();
        response.Headers.Contains(DownloadHeaderConstants.LastChunkIndexHeaderName).Should().BeFalse();
        response.Headers.Contains(DownloadHeaderConstants.PlaintextRangeStartHeaderName).Should().BeFalse();
        response.Headers.Contains(DownloadHeaderConstants.PlaintextRangeEndHeaderName).Should().BeFalse();
        response.Headers.Contains(DownloadHeaderConstants.TotalPlaintextSizeHeaderName).Should().BeFalse();
        response.Headers.Contains(DownloadHeaderConstants.ChunkSizeHeaderName).Should().BeFalse();
        response.Headers.Contains(DownloadHeaderConstants.FinalChunkPlaintextLengthHeaderName).Should().BeFalse();
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldCompleteCliDownloadDecryptWorkflow_EndToEnd()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var cliFixture = await UploadCliDownloadFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(cliFixture.FileId, false));
        var downloadUri = new Uri(fixture.BaseAddress, $"/d/{share.ShareToken}/files/{cliFixture.FileId}");

        using var plaintext = new MemoryStream();
        var downloadResult = await DownloadCliPlaintextAsync(client,
                                                             downloadUri,
                                                             cliFixture.FileId,
                                                             cliFixture.KdfSaltBase64,
                                                             cliFixture.KeyMaterialBase64,
                                                             plaintext,
                                                             null,
                                                             null);

        downloadResult.ResponseMetadata.RequestedRange.Should().BeEquivalentTo(new RequestedPlaintextRangeContract
        {
            Start = 0,
            End = cliFixture.Plaintext.LongLength
        });
        plaintext.ToArray().Should().Equal(cliFixture.Plaintext);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldResumeCliDownloadFromLastDurablePlaintextByte()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var cliFixture = await UploadCliDownloadFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(cliFixture.FileId, false));
        var downloadUri = new Uri(fixture.BaseAddress, $"/d/{share.ShareToken}/files/{cliFixture.FileId}");
        using var durablePlaintext = new MemoryStream();
        const Int64 interruptionOffset = 70;

        var interruptedDownload = await DownloadCliPlaintextAsync(client,
                                                                  downloadUri,
                                                                  cliFixture.FileId,
                                                                  cliFixture.KdfSaltBase64,
                                                                  cliFixture.KeyMaterialBase64,
                                                                  durablePlaintext,
                                                                  null,
                                                                  interruptionOffset);
        interruptedDownload.BytesWritten.Should().Be(interruptionOffset);
        durablePlaintext.ToArray().Should().Equal(cliFixture.Plaintext.Take((Int32)interruptionOffset));

        var resumeRange = new RequestedPlaintextRangeContract
        {
            Start = interruptionOffset,
            End = cliFixture.Plaintext.LongLength
        };
        var resumedDownload = await DownloadCliPlaintextAsync(client,
                                                              downloadUri,
                                                              cliFixture.FileId,
                                                              cliFixture.KdfSaltBase64,
                                                              cliFixture.KeyMaterialBase64,
                                                              durablePlaintext,
                                                              resumeRange,
                                                              null);

        resumedDownload.ResponseMetadata.RequestedRange.Should().BeEquivalentTo(resumeRange);
        resumedDownload.ResponseMetadata.FirstChunkIndex.Should().Be(1);
        resumedDownload.ResponseMetadata.LastChunkIndex.Should().Be(1);
        durablePlaintext.ToArray().Should().Equal(cliFixture.Plaintext);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldRejectCliMode_WhenDirectHttpKeyMaterialIsAlsoProvided()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/d/{share.ShareToken}/files/{directHttpFixture.FileId}?mode=cli");
        request.Headers.Add(DownloadKeyConstants.HeaderName, directHttpFixture.KeyMaterialBase64);

        var response = await client.SendAsync(request);

        await AssertNonPartialErrorResponseAsync(response, HttpStatusCode.BadRequest, """{"error":"Invalid download request."}""");
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldRejectCliMode_OnDirectHttpShare()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{directHttpFixture.FileId}?mode=cli");

        await AssertNonPartialErrorResponseAsync(response, HttpStatusCode.BadRequest, """{"error":"Invalid download request."}""");
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldRejectUnknownMode()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}?mode=unknown");

        await AssertNonPartialErrorResponseAsync(response, HttpStatusCode.BadRequest, """{"error":"Invalid download request."}""");
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldRejectEmptyModeQueryParameter()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));

        var emptyModeResponse = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}?mode=");
        var whitespaceModeResponse = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}?mode=%20");

        await AssertNonPartialErrorResponseAsync(emptyModeResponse, HttpStatusCode.BadRequest, """{"error":"Invalid download request."}""");
        await AssertNonPartialErrorResponseAsync(whitespaceModeResponse, HttpStatusCode.BadRequest, """{"error":"Invalid download request."}""");
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldAcceptDirectHttpKeyMaterial_FromHeader()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));
        client.DefaultRequestHeaders.Add(DownloadKeyConstants.HeaderName, directHttpFixture.KeyMaterialBase64);

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{directHttpFixture.FileId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentLength.Should().Be(directHttpFixture.Plaintext.LongLength);
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl.NoStore.Should().BeTrue();
        response.Headers.AcceptRanges.Should().ContainSingle("bytes");
        response.Headers.GetValues(DownloadHeaderConstants.ModeHeaderName).Should().ContainSingle("direct-http");
        response.Content.Headers.ContentDisposition.Should().NotBeNull();
        response.Content.Headers.ContentDisposition.DispositionType.Should().Be("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.Should().Be("renamed.bin");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(directHttpFixture.Plaintext);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn206_WithAlignedDirectHttpRange()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));
        using var request = CreateByteRangeRequest($"/d/{share.ShareToken}/files/{directHttpFixture.FileId}", 64, 95);
        request.Headers.Add(DownloadKeyConstants.HeaderName, directHttpFixture.KeyMaterialBase64);

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl.NoStore.Should().BeTrue();
        response.Headers.AcceptRanges.Should().ContainSingle("bytes");
        response.Headers.GetValues(DownloadHeaderConstants.ModeHeaderName).Should().ContainSingle("direct-http");
        response.Content.Headers.ContentLength.Should().Be(32);
        response.Content.Headers.ContentRange.Should().NotBeNull();
        response.Content.Headers.ContentRange.From.Should().Be(64);
        response.Content.Headers.ContentRange.To.Should().Be(95);
        response.Content.Headers.ContentRange.Length.Should().Be(directHttpFixture.Plaintext.LongLength);
        response.Content.Headers.ContentDisposition.Should().NotBeNull();
        response.Content.Headers.ContentDisposition.DispositionType.Should().Be("attachment");
        response.Content.Headers.ContentDisposition.FileNameStar.Should().Be("renamed.bin");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(directHttpFixture.Plaintext.Skip(64).Take(32));
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn206_WithMidChunkDirectHttpRange()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));
        using var request = CreateByteRangeRequest($"/d/{share.ShareToken}/files/{directHttpFixture.FileId}", 10, 25);
        request.Headers.Add(DownloadKeyConstants.HeaderName, directHttpFixture.KeyMaterialBase64);

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        response.Content.Headers.ContentLength.Should().Be(16);
        response.Content.Headers.ContentRange!.From.Should().Be(10);
        response.Content.Headers.ContentRange.To.Should().Be(25);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(directHttpFixture.Plaintext.Skip(10).Take(16));
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn206_WithMultiChunkDirectHttpRange()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));
        using var request = CreateByteRangeRequest($"/d/{share.ShareToken}/files/{directHttpFixture.FileId}", 40, 100);
        request.Headers.Add(DownloadKeyConstants.HeaderName, directHttpFixture.KeyMaterialBase64);

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        response.Content.Headers.ContentLength.Should().Be(61);
        response.Content.Headers.ContentRange!.From.Should().Be(40);
        response.Content.Headers.ContentRange.To.Should().Be(100);
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(directHttpFixture.Plaintext.Skip(40).Take(61));
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn416_WhenRangeIsUnsatisfiable()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));
        using var request = CreateByteRangeRequest($"/d/{share.ShareToken}/files/{directHttpFixture.FileId}", 1024, 2048);
        request.Headers.Add(DownloadKeyConstants.HeaderName, directHttpFixture.KeyMaterialBase64);

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be((HttpStatusCode)416);
        response.Headers.AcceptRanges.Should().BeEmpty();
        response.Content.Headers.ContentRange.Should().BeNull();
        response.Content.Headers.ContentLength.Should().Be(0);
        response.Content.Headers.ContentType.Should().BeNull();
        response.Headers.Contains(DownloadHeaderConstants.ModeHeaderName).Should().BeFalse();
        response.Headers.Contains(DownloadHeaderConstants.FileNameHeaderName).Should().BeFalse();
        response.Headers.Contains(DownloadHeaderConstants.FileContentTypeHeaderName).Should().BeFalse();
        (await response.Content.ReadAsByteArrayAsync()).Should().BeEmpty();
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldDecryptDirectHttpFile_ThroughRealUploadAndShareFlow()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));
        client.DefaultRequestHeaders.Add(DownloadKeyConstants.HeaderName, directHttpFixture.KeyMaterialBase64);

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{directHttpFixture.FileId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentLength.Should().Be(directHttpFixture.Plaintext.LongLength);
        response.Headers.GetValues(DownloadHeaderConstants.ModeHeaderName).Should().ContainSingle("direct-http");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(directHttpFixture.Plaintext);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn400_WhenDirectHttpKeyMaterialIsProvidedInHeaderAndQuery()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));
        client.DefaultRequestHeaders.Add(DownloadKeyConstants.HeaderName, directHttpFixture.KeyMaterialBase64);

        var response = await client.GetAsync(
            $"/d/{share.ShareToken}/files/{directHttpFixture.FileId}?{DownloadKeyConstants.QueryParameterName}={directHttpFixture.KeyMaterialBase64}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldSanitizeFileNameWithControlCharacters()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var reservedFileId = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        var payload = CreateDirectHttpPayload(reservedFileId);
        var fileNameWithControlCharacters = "malicious\r\nX-Injected-Header: evil\r\n\u0085file.bin";
        var uploadMetadata = CreateValidMetadataPayload(reservedFileId,
                                                        fileNameWithControlCharacters,
                                                        payload.Plaintext.LongLength,
                                                        payload.Ciphertext.LongLength,
                                                        payload.ChunkSize,
                                                        payload.ChunkCount,
                                                        payload.KdfSaltBase64);
        var previousAuthorization = client.DefaultRequestHeaders.Authorization;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        using var requestContent = CreateValidUploadContent(uploadMetadata, payload.Ciphertext);
        var uploadResponse = await client.PostAsync("/api/uploads", requestContent);
        client.DefaultRequestHeaders.Authorization = previousAuthorization;
        uploadResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(reservedFileId, false, true, displayName: null));
        client.DefaultRequestHeaders.Add(DownloadKeyConstants.HeaderName, payload.KeyMaterialBase64);

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{reservedFileId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Should().NotContain(h => h.Key.Equals("X-Injected-Header", StringComparison.OrdinalIgnoreCase),
                                             "control characters in filename must not allow header injection");
        var sanitizedFileName = Uri.UnescapeDataString(response.Headers.GetValues(DownloadHeaderConstants.FileNameHeaderName).Single());
        sanitizedFileName.Should().Be("maliciousX-Injected-Header: evilfile.bin");
        sanitizedFileName.Should().NotContain("\r").And.NotContain("\n",
                                                                   "filename with CR/LF must be sanitized before being written to response headers");
        sanitizedFileName.Any(Char.IsControl).Should().BeFalse("all control characters, including C1 controls, must be removed from mirrored filename headers");
        response.Content.Headers.ContentDisposition.Should().NotBeNull();
        response.Content.Headers.ContentDisposition.FileNameStar.Should().NotContain("\r").And.NotContain("\n",
                                                                                                          "Content-Disposition must use the sanitized filename");
        response.Content.Headers.ContentDisposition.FileNameStar.Any(Char.IsControl)
                .Should()
                .BeFalse("Content-Disposition must also strip persisted C1 control characters");
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldSanitizeAllControlCharacters_FromPersistedContentTypeHeader()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var reservedFileId = await ReserveFileIdAsync(client, fixture.BootstrapToken);
        var payload = CreateDirectHttpPayload(reservedFileId);
        var uploadMetadata = CreateValidMetadataPayload(reservedFileId,
                                                        "test.bin",
                                                        payload.Plaintext.LongLength,
                                                        payload.Ciphertext.LongLength,
                                                        payload.ChunkSize,
                                                        payload.ChunkCount,
                                                        payload.KdfSaltBase64);
        var previousAuthorization = client.DefaultRequestHeaders.Authorization;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.BootstrapToken);
        using var requestContent = CreateValidUploadContent(uploadMetadata, payload.Ciphertext);
        var uploadResponse = await client.PostAsync("/api/uploads", requestContent);
        client.DefaultRequestHeaders.Authorization = previousAuthorization;
        uploadResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        OverwriteStoredUploadContentType(fixture.MetadataDatabasePath,
                                         reservedFileId,
                                         "text/plain;\u0085charset=\0utf-8\u007F");
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(reservedFileId, false, true));
        client.DefaultRequestHeaders.Add(DownloadKeyConstants.HeaderName, payload.KeyMaterialBase64);

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{reservedFileId}");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
                                        "download should succeed even when stored content-type is malformed");
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream",
                                                                    "invalid content-type should fallback to application/octet-stream to prevent 500 error");
        var sanitizedContentType = Uri.UnescapeDataString(response.Headers.GetValues(DownloadHeaderConstants.FileContentTypeHeaderName).Single());
        sanitizedContentType.Any(Char.IsControl).Should()
                            .BeFalse("X-ShadowDrop-File-Content-Type header should remove all control characters before being written");
        sanitizedContentType.Should().Be("text/plain;charset=utf-8",
                                         "sanitizer should remove control characters while preserving safe content");
    }

    [TestCaseSource(nameof(MirroredFileNameCases))]
    public async Task PublicDownloadEndpoint_ShouldPercentEncodeSanitizedFileName(String displayName, String expectedFileName, Boolean directHttp)
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();

        var response = await DownloadSharedFileAsync(fixture, client, directHttp, displayName);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var fileNameHeader = response.Headers.GetValues(DownloadHeaderConstants.FileNameHeaderName).Single();
        fileNameHeader.Should().MatchRegex(VisibleAsciiPattern, "Kestrel rejects non-ASCII response header characters");
        Uri.UnescapeDataString(fileNameHeader).Should().Be(expectedFileName);
        if (directHttp)
        {
            response.Content.Headers.ContentDisposition.Should().NotBeNull();
            response.Content.Headers.ContentDisposition.FileNameStar.Should().Be(expectedFileName);
        }
    }

    [TestCaseSource(nameof(UnsafeStoredContentTypeCases))]
    public async Task PublicDownloadEndpoint_ShouldFallBackAndPercentEncode_WhenStoredContentTypeIsNotHeaderSafe(String storedContentType,
                                                                                                                 String expectedMirroredContentType,
                                                                                                                 Boolean directHttp)
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();

        var response = await DownloadSharedFileAsync(fixture, client, directHttp, storedContentType: storedContentType);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType.Should().NotBeNull();
        response.Content.Headers.ContentType.MediaType.Should().Be(directHttp ? "application/octet-stream" : DownloadHeaderConstants.CliDownloadContentType,
                                                                   "a stored content type Kestrel would reject must not reach the Content-Type header");
        var contentTypeHeader = response.Headers.GetValues(DownloadHeaderConstants.FileContentTypeHeaderName).Single();
        contentTypeHeader.Should().MatchRegex(VisibleAsciiPattern, "Kestrel rejects non-ASCII response header characters");
        Uri.UnescapeDataString(contentTypeHeader).Should().Be(expectedMirroredContentType);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn400_WhenDirectHttpKeyMaterialIsMissingFromHeaderAndQuery()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{directHttpFixture.FileId}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldAcceptDirectHttpKeyMaterial_FromQueryParameter()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));

        var response = await client.GetAsync(
            $"/d/{share.ShareToken}/files/{directHttpFixture.FileId}?{DownloadKeyConstants.QueryParameterName}={WebUtility.UrlEncode(directHttpFixture.KeyMaterialBase64)}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentLength.Should().Be(directHttpFixture.Plaintext.LongLength);
        response.Headers.GetValues(DownloadHeaderConstants.ModeHeaderName).Should().ContainSingle("direct-http");
        (await response.Content.ReadAsByteArrayAsync()).Should().Equal(directHttpFixture.Plaintext);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn400_WhenDirectHttpKeyMaterialIsWrong()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));
        client.DefaultRequestHeaders.Add(DownloadKeyConstants.HeaderName, directHttpFixture.WrongKeyMaterialBase64);

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{directHttpFixture.FileId}");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldRejectRangeRequestWithoutPartialHeaders_WhenDirectHttpKeyMaterialIsInvalid()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));
        using var request = CreateByteRangeRequest($"/d/{share.ShareToken}/files/{directHttpFixture.FileId}", 0, 31);
        request.Headers.Add(DownloadKeyConstants.HeaderName, directHttpFixture.WrongKeyMaterialBase64);

        var response = await client.SendAsync(request);

        await AssertNonPartialErrorResponseAsync(response, HttpStatusCode.BadRequest, """{"error":"Invalid download request."}""");
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn404_WhenStreamedCliBlobIsMissing()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client, fixture.BootstrapToken, CreateValidShareRequest(fileId, false));
        DeleteUploadedBlob(fixture, fileId);

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{fileId}?mode=cli");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn404_WhenDirectHttpBlobIsMissing()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(directHttpFixture.FileId, false, true));
        DeleteUploadedBlob(fixture, directHttpFixture.FileId);
        client.DefaultRequestHeaders.Add(DownloadKeyConstants.HeaderName, directHttpFixture.KeyMaterialBase64);

        var response = await client.GetAsync($"/d/{share.ShareToken}/files/{directHttpFixture.FileId}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn401_WhenShareTokenIsInvalid()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: true);
        using var client = fixture.CreateClient();
        var fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);

        var response = await client.GetAsync($"/d/{Guid.NewGuid():N}/files/{fileId}");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task PublicDownloadEndpoint_ShouldReturn404_WhenPublicDownloadsAreDisabled()
    {
        await using var fixture = new TestApiFactory(enablePublicDownloads: false);
        using var client = fixture.CreateClient();

        var response = await client.GetAsync($"/d/{Guid.NewGuid():N}/files/{Guid.NewGuid()}");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Test]
    public void Startup_ShouldFail_WhenBootstrapAdminTokenIsMissingOnFirstBoot()
    {
        using var fixture = new TestApiFactory(withBootstrapToken: false);

        // The assertion below invokes the delegate before the fixture is disposed.
        // ReSharper disable once AccessToDisposedClosure
        Action act = () => fixture.CreateClient();

        act.Should().Throw<InvalidOperationException>();
    }

    [Test]
    public void Startup_ShouldFail_WhenBootstrapAdminTokenUsesUploadCredentialNamespace()
    {
        using var fixture = new TestApiFactory(bootstrapToken: UploadCredentialToken.Create().Token);

        // The assertion below invokes the delegate before the fixture is disposed.
        // ReSharper disable once AccessToDisposedClosure
        Action act = () => fixture.CreateClient();

        act.Should().Throw<InvalidOperationException>();
    }

    [Test]
    public async Task Config_RelativePaths_ShouldBeResolvedToAbsolutePathsUnderContentRoot()
    {
        await using var fixture = new TestApiFactory(useRelativePaths: true);
        using var client = fixture.CreateClient();

        _ = await client.GetAsync("/health/live");

        var options = fixture.Services.GetRequiredService<ShadowDropOptions>();
        var contentRoot = fixture.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;

        Path.IsPathRooted(options.Metadata.LiteDbPath).Should().BeTrue("a relative metadata path must be resolved to an absolute path");
        Path.IsPathRooted(options.Storage.LocalRoot).Should().BeTrue("a relative storage path must be resolved to an absolute path");
        options.Metadata.LiteDbPath.Should().StartWith(contentRoot, "the resolved metadata path must be anchored to the content root");
        options.Storage.LocalRoot.Should().StartWith(contentRoot, "the resolved storage path must be anchored to the content root");
        options.Cleanup.CronExpression.Should().Be("0 */2 * * *");
        Directory.Exists(Path.GetDirectoryName(options.Metadata.LiteDbPath)).Should().BeTrue();
        Directory.Exists(options.Storage.LocalRoot).Should().BeTrue();
    }

    [Test]
    public void Config_ShouldDefaultUploadMaxBytes_WhenNotConfigured()
    {
        var rootDirectory = Path.Combine(TestContext.CurrentContext.WorkDirectory,
                                         "artifacts",
                                         "upload-max-bytes-default",
                                         Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootDirectory);
        var configuration = new ConfigurationBuilder()
                            .AddInMemoryCollection(new Dictionary<String, String?>
                            {
                                ["ShadowDrop:Metadata:LiteDbPath"] = "metadata/shadowdrop.db",
                                ["ShadowDrop:Storage:LocalRoot"] = "storage",
                                ["ShadowDrop:Cleanup:CronExpression"] = "0 */2 * * *"
                            })
                            .Build();

        try
        {
            var options = ShadowDropOptionsBinding.BindAndValidate(configuration, rootDirectory);

            options.Upload.MaxBytes.Should().Be(4L * 1024 * 1024 * 1024);
        }
        finally
        {
            if (Directory.Exists(rootDirectory))
            {
                Directory.Delete(rootDirectory, true);
            }
        }
    }

    [TestCase("0")]
    [TestCase("-1")]
    [TestCase("131072")]
    public void Config_ShouldFail_WhenUploadMaxBytesDoesNotExceedMultipartEnvelopeAllowance(String maxBytes)
    {
        var rootDirectory = Path.Combine(TestContext.CurrentContext.WorkDirectory,
                                         "artifacts",
                                         "upload-max-bytes-invalid",
                                         Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootDirectory);
        var configuration = new ConfigurationBuilder()
                            .AddInMemoryCollection(new Dictionary<String, String?>
                            {
                                ["ShadowDrop:Metadata:LiteDbPath"] = "metadata/shadowdrop.db",
                                ["ShadowDrop:Storage:LocalRoot"] = "storage",
                                ["ShadowDrop:Cleanup:CronExpression"] = "0 */2 * * *",
                                ["ShadowDrop:Upload:MaxBytes"] = maxBytes
                            })
                            .Build();

        try
        {
            Action act = () => ShadowDropOptionsBinding.BindAndValidate(configuration, rootDirectory);

            act.Should().Throw<InvalidOperationException>()
               .WithMessage("*ShadowDrop:Upload:MaxBytes*");
        }
        finally
        {
            if (Directory.Exists(rootDirectory))
            {
                Directory.Delete(rootDirectory, true);
            }
        }
    }

    [Test]
    public void Config_ShouldFail_WhenCleanupCronExpressionIsInvalid()
    {
        var rootDirectory = Path.Combine(TestContext.CurrentContext.WorkDirectory,
                                         "artifacts",
                                         "invalid-cleanup-cron",
                                         Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootDirectory);
        var configuration = new ConfigurationBuilder()
                            .AddInMemoryCollection(new Dictionary<String, String?>
                            {
                                ["ShadowDrop:Metadata:LiteDbPath"] = "metadata/shadowdrop.db",
                                ["ShadowDrop:Storage:LocalRoot"] = "storage",
                                ["ShadowDrop:Cleanup:CronExpression"] = "not-a-cron-expression"
                            })
                            .Build();

        try
        {
            Action act = () => ShadowDropOptionsBinding.BindAndValidate(configuration, rootDirectory);

            act.Should().Throw<InvalidOperationException>()
               .WithMessage("*ShadowDrop:Cleanup:CronExpression*");
        }
        finally
        {
            if (Directory.Exists(rootDirectory))
            {
                Directory.Delete(rootDirectory, true);
            }
        }
    }

    [Test]
    public async Task Startup_ShouldSucceed_WhenAdminOperationsAreDisabled_EvenWithoutBootstrapToken()
    {
        await using var fixture = new TestApiFactory(false, withBootstrapToken: false);
        using var client = fixture.CreateClient();

        var response = await client.GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
                                        "when admin operations are disabled, AdminTokenService is never initialized so no bootstrap token is required");
    }

    [Test]
    public async Task Startup_BootstrapFailure_ShouldLeaveEnvironmentClean_ForSubsequentStartup()
    {
        var tokenBefore = Environment.GetEnvironmentVariable(TestApiFactory.BootstrapTokenEnvironmentVariable);

        var failedFixture = new TestApiFactory(withBootstrapToken: false);
        Action act = () => failedFixture.CreateClient();
        act.Should().Throw<InvalidOperationException>();
        await failedFixture.DisposeAsync();

        Environment.GetEnvironmentVariable(TestApiFactory.BootstrapTokenEnvironmentVariable).Should().Be(tokenBefore,
                                                                                                         "disposal of a failed factory must restore the bootstrap token environment variable to its pre-test state");

        await using var healthyFixture = new TestApiFactory();
        using var client = healthyFixture.CreateClient();
        var response = await client.GetAsync("/health/live");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
                                        "disposal of a failed factory must restore environment variables so subsequent factories can start");
    }

    private static IEnumerable<TestCaseData> MirroredFileNameCases()
    {
        var longUtf8Name = String.Concat(Enumerable.Repeat("ñ", 200));
        return InBothDownloadModes(("mañana.bin", "mañana.bin"),
                                   ("日本語ファイル.bin", "日本語ファイル.bin"),
                                   ("📄 report.pdf", "📄 report.pdf"),
                                   // A two-byte character must not be split: 127 × 2 bytes fit into 255 bytes, the 128th does not.
                                   (longUtf8Name, longUtf8Name[..127]),
                                   // The four-byte surrogate pair would end at byte 257, so it is dropped as a whole instead of being split.
                                   ($"{new String('a', 253)}😀.bin", new String('a', 253)),
                                   // A name that is empty after sanitization falls back to "download".
                                   ("\u0001\u0002", "download"));
    }

    private static IEnumerable<TestCaseData> UnsafeStoredContentTypeCases() =>
        InBothDownloadModes(("text/plain; charset=\"ñ\"", "text/plain; charset=\"ñ\""),
                            // MediaTypeHeaderValue accepts these quoted control characters, Kestrel does not.
                            ("text/plain; charset=\"a\u0001b\"", "text/plain; charset=\"ab\""),
                            ("text/plain; charset=\"a\u007Fb\"", "text/plain; charset=\"ab\""));

    private static IEnumerable<TestCaseData> InBothDownloadModes(params (String Stored, String Expected)[] cases)
    {
        foreach (var directHttp in new[]
                 {
                     false,
                     true
                 })
        {
            foreach (var (stored, expected) in cases)
            {
                yield return new TestCaseData(stored, expected, directHttp);
            }
        }
    }

    private static async Task<HttpResponseMessage> DownloadSharedFileAsync(TestApiFactory fixture,
                                                                           HttpClient client,
                                                                           Boolean directHttp,
                                                                           String displayName = "renamed.bin",
                                                                           String? storedContentType = null)
    {
        Guid fileId;
        String? keyMaterialBase64 = null;
        if (directHttp)
        {
            var directHttpFixture = await UploadDirectHttpFileAsync(client, fixture.BootstrapToken);
            fileId = directHttpFixture.FileId;
            keyMaterialBase64 = directHttpFixture.KeyMaterialBase64;
        }
        else
        {
            fileId = await UploadValidFileAsync(client, fixture.BootstrapToken);
        }

        if (storedContentType is not null)
        {
            OverwriteStoredUploadContentType(fixture.MetadataDatabasePath, fileId, storedContentType);
        }

        var share = await CreateShareAsync(client,
                                           fixture.BootstrapToken,
                                           CreateValidShareRequest(fileId, false, directHttp, displayName: displayName));
        using var request = new HttpRequestMessage(HttpMethod.Get,
                                                   directHttp
                                                       ? $"/d/{share.ShareToken}/files/{fileId}"
                                                       : $"/d/{share.ShareToken}/files/{fileId}?mode=cli");
        if (keyMaterialBase64 is not null)
        {
            request.Headers.Add(DownloadKeyConstants.HeaderName, keyMaterialBase64);
        }

        return await client.SendAsync(request);
    }

    private static String? Scalar(LogEvent logEvent, String name) =>
        logEvent.Properties.TryGetValue(name, out var value) && value is ScalarValue { Value: { } scalar }
            ? scalar.ToString()
            : null;

    private static async Task AssertOperationalReasonAsync(HttpResponseMessage response, String expectedReason)
    {
        var error = await response.Content.ReadFromJsonAsync<OperationalErrorContract>();
        error.Should().NotBeNull();
        error.Reason.Should().Be(expectedReason);
    }


    private static CreateShareRequest CreateValidShareRequest(Guid fileId,
                                                              Boolean generateDownloadBearerToken,
                                                              Boolean directHttpEnabled = false,
                                                              DateTimeOffset? expiresAtUtc = null,
                                                              String? displayName = "renamed.bin") =>
        new(expiresAtUtc ?? DateTimeOffset.UtcNow.AddDays(1),
            [new CreateShareFileRequest(fileId, displayName)],
            directHttpEnabled,
            generateDownloadBearerToken,
            generateDownloadBearerToken ? DateTimeOffset.UtcNow.AddHours(12) : null);

    private static async Task<CreateShareResult> CreateShareAsync(HttpClient client, String bootstrapToken, CreateShareRequest request)
    {
        var previousAuthorization = client.DefaultRequestHeaders.Authorization;

        try
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bootstrapToken);
            var response = await client.PostAsJsonAsync("/api/shares", request);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            return JsonSerializer.Deserialize<CreateShareResult>(await response.Content.ReadAsStringAsync(), JsonOptions)!;
        }
        finally
        {
            client.DefaultRequestHeaders.Authorization = previousAuthorization;
        }
    }

    private static async Task<HttpResponseMessage> RevokeShareAsync(HttpClient client, String bootstrapToken, Guid shareId)
    {
        var previousAuthorization = client.DefaultRequestHeaders.Authorization;

        try
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bootstrapToken);
            return await client.PostAsync($"/api/admin/shares/{shareId}/revoke", null);
        }
        finally
        {
            client.DefaultRequestHeaders.Authorization = previousAuthorization;
        }
    }

    private static async Task<Guid> UploadValidFileAsync(HttpClient client, String bootstrapToken)
    {
        var reservedFileId = await ReserveFileIdAsync(client, bootstrapToken);
        var previousAuthorization = client.DefaultRequestHeaders.Authorization;

        try
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bootstrapToken);
            using var requestContent = CreateValidUploadContent(CreateValidMetadataPayload(reservedFileId));
            var response = await client.PostAsync("/api/uploads", requestContent);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            var payload = await response.Content.ReadAsStringAsync();
            return JsonSerializer.Deserialize<UploadResult>(payload, JsonOptions)!.FileId;
        }
        finally
        {
            client.DefaultRequestHeaders.Authorization = previousAuthorization;
        }
    }

    private static async Task<DirectHttpDownloadFixture> UploadDirectHttpFileAsync(HttpClient client, String bootstrapToken)
    {
        var reservedFileId = await ReserveFileIdAsync(client, bootstrapToken);
        var payload = CreateDirectHttpPayload(reservedFileId);
        var uploadMetadata = CreateValidMetadataPayload(reservedFileId,
                                                        "cipher.bin",
                                                        payload.Plaintext.LongLength,
                                                        payload.Ciphertext.LongLength,
                                                        payload.ChunkSize,
                                                        payload.ChunkCount,
                                                        payload.KdfSaltBase64,
                                                        payload.PlaintextSha256);
        var previousAuthorization = client.DefaultRequestHeaders.Authorization;

        try
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bootstrapToken);
            using var requestContent = CreateValidUploadContent(uploadMetadata, payload.Ciphertext);
            var response = await client.PostAsync("/api/uploads", requestContent);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            var uploadResult = JsonSerializer.Deserialize<UploadResult>(await response.Content.ReadAsStringAsync(), JsonOptions);
            uploadResult.Should().NotBeNull();
            uploadResult.FileId.Should().Be(reservedFileId);
        }
        finally
        {
            client.DefaultRequestHeaders.Authorization = previousAuthorization;
        }

        return new DirectHttpDownloadFixture(String.Empty, reservedFileId, payload.KeyMaterialBase64, payload.WrongKeyMaterialBase64, payload.Plaintext);
    }

    private static async Task<CliDownloadFixture> UploadCliDownloadFileAsync(HttpClient client, String bootstrapToken)
    {
        var reservedFileId = await ReserveFileIdAsync(client, bootstrapToken);
        var payload = CreateDirectHttpPayload(reservedFileId);
        var uploadMetadata = CreateValidMetadataPayload(reservedFileId,
                                                        "cipher.bin",
                                                        payload.Plaintext.LongLength,
                                                        payload.Ciphertext.LongLength,
                                                        payload.ChunkSize,
                                                        payload.ChunkCount,
                                                        payload.KdfSaltBase64,
                                                        payload.PlaintextSha256);
        var previousAuthorization = client.DefaultRequestHeaders.Authorization;

        try
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bootstrapToken);
            using var requestContent = CreateValidUploadContent(uploadMetadata, payload.Ciphertext);
            var response = await client.PostAsync("/api/uploads", requestContent);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
        }
        finally
        {
            client.DefaultRequestHeaders.Authorization = previousAuthorization;
        }

        return new CliDownloadFixture(reservedFileId, payload.KeyMaterialBase64, payload.KdfSaltBase64, payload.Plaintext);
    }

    private static async Task<Guid> ReserveFileIdAsync(HttpClient client, String bootstrapToken)
    {
        var previousAuthorization = client.DefaultRequestHeaders.Authorization;

        try
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bootstrapToken);
            var response = await client.PostAsync("/api/uploads/reservations", null);
            response.StatusCode.Should().Be(HttpStatusCode.Created);
            var reservation = JsonSerializer.Deserialize<UploadReservationResult>(await response.Content.ReadAsStringAsync(), JsonOptions);
            reservation.Should().NotBeNull();
            reservation.FileId.Should().NotBe(Guid.Empty);
            return reservation.FileId;
        }
        finally
        {
            client.DefaultRequestHeaders.Authorization = previousAuthorization;
        }
    }

    private static void DeleteUploadedBlob(TestApiFactory fixture, Guid fileId)
    {
        var repository = fixture.Services.GetRequiredService<IUploadedFileMetadataRepository>();
        var uploadedFile = repository.GetAsync(fileId, CancellationToken.None).GetAwaiter().GetResult();
        uploadedFile.Should().NotBeNull();

        var blobPath = Path.Combine(fixture.LocalStorageRoot, uploadedFile.BlobKey);
        File.Exists(blobPath).Should().BeTrue();
        File.Delete(blobPath);
        File.Exists(blobPath).Should().BeFalse();
    }

    private static void ExpireReservation(String databasePath, Guid fileId)
    {
        using var database = new LiteDatabase(databasePath);
        var collection = database.GetCollection("uploaded_files");
        var document = collection.FindById(fileId);
        ((Object?)document).Should().NotBeNull();
        document["ReservedAtUnixTimeMilliseconds"] = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds();
        collection.Update(document);
    }

    private static void OverwriteStoredUploadContentType(String databasePath, Guid fileId, String contentType)
    {
        using var database = new LiteDatabase(databasePath);
        var collection = database.GetCollection("uploaded_files");
        var document = collection.FindById(fileId);
        ((Object?)document).Should().NotBeNull();
        document["ContentType"] = contentType;
        collection.Update(document);
    }

    private static async Task AssertNonPartialErrorResponseAsync(HttpResponseMessage response, HttpStatusCode expectedStatusCode, String expectedBody = "")
    {
        response.StatusCode.Should().Be(expectedStatusCode);
        response.StatusCode.Should().NotBe(HttpStatusCode.PartialContent);
        response.Content.Headers.ContentRange.Should().BeNull();
        response.Headers.AcceptRanges.Should().ContainSingle("bytes");
        response.Headers.Contains(DownloadHeaderConstants.ModeHeaderName).Should().BeFalse();
        (await response.Content.ReadAsStringAsync()).Should().Be(expectedBody);
    }

    private static HttpRequestMessage CreateByteRangeRequest(String requestUri, Int64 from, Int64 to)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Range = new RangeHeaderValue(from, to);
        return request;
    }

    private static HttpRequestMessage CreateRawRangeRequest(String requestUri, String rangeHeaderValue)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.TryAddWithoutValidation("Range", rangeHeaderValue).Should().BeTrue();
        return request;
    }

    private static Int32 GetChunkPlaintextLength(CliDownloadMetadataContract metadata, Int64 chunkIndex)
    {
        var lastChunkIndex = (metadata.TotalPlaintextSize - 1) / metadata.ChunkSize;
        return chunkIndex == lastChunkIndex
            ? metadata.FinalChunkPlaintextLength
            : metadata.ChunkSize;
    }

    private static async Task<CliDownloadExecutionResult> DownloadCliPlaintextAsync(HttpClient client,
                                                                                    Uri downloadUri,
                                                                                    Guid fileId,
                                                                                    String kdfSaltBase64,
                                                                                    String keyMaterialBase64,
                                                                                    MemoryStream destination,
                                                                                    RequestedPlaintextRangeContract? requestedRange,
                                                                                    Int64? stopAfterDurableBytes)
    {
        using var request = CliDownloadRequestFactory.CreateGetRequest(downloadUri, requestedRange: requestedRange);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var parsedResponse = CliDownloadResponseParser.Parse(response, requestedRange);
        await using var encryptedContent = parsedResponse.ContentStream;
        var metadata = parsedResponse.Metadata;
        var responsePlaintextRange = metadata.RequestedRange;
        var durableLimit = stopAfterDurableBytes ?? Int64.MaxValue;
        var bytesWritten = 0L;
        var kdfSalt = Convert.FromBase64String(kdfSaltBase64);
        var shareSecretBytes = Convert.FromBase64String(keyMaterialBase64);

        using var shareSecret = ShareSecret.FromBytes(shareSecretBytes);
        using var contentKey = ChunkEncryptionService.DeriveContentKey(shareSecret, new FileEncryptionContext(fileId, kdfSalt));

        for (var chunkIndex = metadata.FirstChunkIndex;
             chunkIndex <= metadata.LastChunkIndex && bytesWritten < durableLimit;
             chunkIndex++)
        {
            var plaintextChunkLength = GetChunkPlaintextLength(metadata, chunkIndex);
            var encryptedChunk = new Byte[plaintextChunkLength + 16];
            await encryptedContent.ReadExactlyAsync(encryptedChunk, CancellationToken.None);

            var decryptedChunk = ChunkEncryptionService.DecryptChunk(new EncryptedChunk(encryptedChunk),
                                                                     contentKey,
                                                                     new ChunkMetadata(CryptoVersion.V1,
                                                                                       CryptoAlgorithm.Aes256Gcm,
                                                                                       fileId,
                                                                                       metadata.ChunkSize,
                                                                                       chunkIndex,
                                                                                       plaintextChunkLength,
                                                                                       chunkIndex == (metadata.TotalPlaintextSize - 1) / metadata.ChunkSize));
            var chunkPlaintextStart = chunkIndex * metadata.ChunkSize;
            var sliceStart = (Int32)Math.Max(responsePlaintextRange.Start, chunkPlaintextStart) - (Int32)chunkPlaintextStart;
            var sliceEndExclusive = (Int32)Math.Min(responsePlaintextRange.End, chunkPlaintextStart + plaintextChunkLength) - (Int32)chunkPlaintextStart;
            var availablePlaintextLength = sliceEndExclusive - sliceStart;
            if (availablePlaintextLength <= 0)
            {
                continue;
            }

            var bytesToWrite = (Int32)Math.Min(availablePlaintextLength, durableLimit - bytesWritten);
            await destination.WriteAsync(decryptedChunk.AsMemory(sliceStart, bytesToWrite));
            bytesWritten += bytesToWrite;
        }

        return new CliDownloadExecutionResult(bytesWritten, metadata);
    }

    private static Byte[] CreateCiphertext() => Enumerable.Range(0, 160).Select(value => (Byte)value).ToArray();

    internal static DirectHttpPayload CreateDirectHttpPayload(Guid fileId, Int32 length = 128, Int32 chunkSize = 64)
    {
        var plaintext = Enumerable.Range(0, length).Select(value => (Byte)(255 - (value % 251))).ToArray();
        var keyMaterial = Enumerable.Range(1, 32).Select(value => (Byte)value).ToArray();
        var wrongKeyMaterial = Enumerable.Range(65, 32).Select(value => (Byte)value).ToArray();
        var kdfSalt = Enumerable.Range(129, 32).Select(value => (Byte)value).ToArray();
        using var shareSecret = ShareSecret.FromBytes(keyMaterial);
        var context = new FileEncryptionContext(fileId, kdfSalt);
        using var contentKey = ChunkEncryptionService.DeriveContentKey(shareSecret, context);
        using var ciphertext = new MemoryStream();
        var chunkCount = (plaintext.LongLength + chunkSize - 1) / chunkSize;

        for (var chunkIndex = 0L; chunkIndex < chunkCount; chunkIndex++)
        {
            var chunkPlaintext = plaintext.Skip((Int32)(chunkIndex * chunkSize)).Take(chunkSize).ToArray();
            var metadata = new ChunkMetadata(CryptoVersion.V1,
                                             CryptoAlgorithm.Aes256Gcm,
                                             fileId,
                                             chunkSize,
                                             chunkIndex,
                                             chunkPlaintext.Length,
                                             chunkIndex == chunkCount - 1);
            var encryptedChunk = ChunkEncryptionService.EncryptChunk(chunkPlaintext, contentKey, metadata);
            ciphertext.Write(encryptedChunk.Ciphertext);
        }

        return new DirectHttpPayload(ciphertext.ToArray(),
                                     plaintext,
                                     chunkSize,
                                     chunkCount,
                                     Convert.ToBase64String(kdfSalt),
                                     Convert.ToBase64String(keyMaterial),
                                     Convert.ToBase64String(wrongKeyMaterial),
                                     Convert.ToHexStringLower(SHA256.HashData(plaintext)));
    }

    private static UploadMetadataPayload CreateValidMetadataPayload(Guid? fileId = null,
                                                                    String originalFileName = "cipher.bin",
                                                                    Int64 plaintextLength = 128,
                                                                    Int64? encryptedLength = null,
                                                                    Int32 chunkSize = 64,
                                                                    Int64 chunkCount = 2,
                                                                    String? kdfSalt = null,
                                                                    String? plaintextSha256 = null,
                                                                    String? contentType = null)
    {
        var ciphertext = CreateCiphertext();
        return new UploadMetadataPayload(
            fileId ?? Guid.NewGuid(),
            originalFileName,
            plaintextLength,
            encryptedLength ?? ciphertext.LongLength,
            contentType ?? "application/octet-stream",
            FormatConstants.EncryptionFormatVersion,
            FormatConstants.Aes256GcmAlgorithmId,
            chunkSize,
            chunkCount,
            kdfSalt ?? Convert.ToBase64String(Enumerable.Range(0, 32).Select(value => (Byte)value).ToArray()),
            plaintextSha256 ?? new String('a', 64));
    }

    internal static MultipartFormDataContent CreateUploadForReservation(Guid id) =>
        CreateValidUploadContent(CreateValidMetadataPayload(id));

    private static MultipartFormDataContent CreateValidUploadContent(UploadMetadataPayload? metadata = null,
                                                                     Byte[]? ciphertext = null,
                                                                     String metadataContentType = "application/json",
                                                                     String contentContentType = "application/octet-stream",
                                                                     Boolean includeUnexpectedSection = false)
    {
        metadata ??= CreateValidMetadataPayload();

        var content = new MultipartFormDataContent();
        var metadataContent = new StringContent(JsonSerializer.Serialize(metadata, JsonOptions), Encoding.UTF8);
        metadataContent.Headers.ContentType = MediaTypeHeaderValue.Parse(metadataContentType);
        content.Add(metadataContent, "metadata");

        var fileContent = new ByteArrayContent(ciphertext ?? CreateCiphertext());
        fileContent.Headers.ContentType = MediaTypeHeaderValue.Parse(contentContentType);
        content.Add(fileContent, "content", "cipher.bin");

        if (includeUnexpectedSection)
        {
            content.Add(new StringContent("surprise", Encoding.UTF8), "unexpected");
        }

        return content;
    }

    private sealed class BrokenUpload : MemoryStream
    {
        private readonly Exception _failure;
        public BrokenUpload(Exception failure) => _failure = failure;

        public override async Task CopyToAsync(Stream destination, Int32 bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync(new Byte[1], cancellationToken);
            throw _failure;
        }
    }

    private sealed class AdminTokenCredentialDocument
    {
        public Int32 Iterations { get; set; }

        public String SaltBase64 { get; set; } = String.Empty;

        public String TokenHashBase64 { get; set; } = String.Empty;
    }

    /// <summary>
    /// Captures emitted log events. The API registers Serilog with <c>writeToProviders: false</c>, so an
    /// <see cref="Microsoft.Extensions.Logging.ILoggerProvider"/> would never be called; <c>ReadFrom.Services</c> does pick up sinks from DI.
    /// </summary>
    private sealed class CapturingLogSink : ILogEventSink
    {
        private readonly List<LogEvent> _events = [];

        public IReadOnlyList<LogEvent> Events
        {
            get
            {
                lock (_events)
                {
                    return [.. _events];
                }
            }
        }

        public void Emit(LogEvent logEvent)
        {
            lock (_events)
            {
                _events.Add(logEvent);
            }
        }
    }

    /// <summary>
    /// Returns exactly one share page entry so the share-list request reaches its batch file projection, and optionally the
    /// matching full record so a share inspection reaches the same projection.
    /// </summary>
    private sealed class SingleShareMetadataRepository : IShareMetadataRepository
    {
        private readonly ShareRecord? _record;
        private readonly ShareListRecord _share;

        public SingleShareMetadataRepository(ShareListRecord share, ShareRecord? record = null)
        {
            _share = share;
            _record = record;
        }

        public Task<Int64> CountMatchingAsync(ShareListQuery query, CancellationToken cancellationToken) => Task.FromResult(1L);

        public Task CreateAsync(ShareRecord record, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ShareRecord?> GetAsync(Guid shareId, CancellationToken cancellationToken)
        {
            if (_record is null)
            {
                throw new NotSupportedException();
            }

            return Task.FromResult(_record.ShareId == shareId ? _record : null);
        }

        public Task<ShareRecord?> GetByShareTokenHashAsync(
            String shareTokenHashBase64,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<ShareRecord>> GetCleanupCandidatesAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ShareRecord>>([]);

        public Task<ShareListRepositoryPage> GetListPageAsync(ShareListQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(new ShareListRepositoryPage([_share], null));

        public Task<ShareStatusCounts> GetStatusCountsAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            Task.FromResult(new ShareStatusCounts(0, 0, 0, 0, 0));

        public Task<Boolean> TryRecordCleanupAttemptAsync(Guid shareId, ShareCleanupState cleanupState, DateTimeOffset completedAtUtc,
                                                          IReadOnlyCollection<String> failureCategories,
                                                          CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Boolean> TryRevokeAsync(Guid shareId, DateTimeOffset revokedAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// Makes the bounded batch file projection unusable, either by failing outright, by returning fewer rows than were
    /// requested, or by returning irreconcilable duplicate rows for the same file.
    /// </summary>
    private sealed class UnusableFileProjectionRepository : IUploadedFileMetadataRepository
    {
        private readonly Func<IReadOnlyCollection<Guid>, IReadOnlyList<UploadedFileListProjection>> _projection;

        private UnusableFileProjectionRepository(
            Func<IReadOnlyCollection<Guid>, IReadOnlyList<UploadedFileListProjection>> projection)
        {
            _projection = projection;
        }

        public Int32 ProjectionCalls { get; private set; }

        /// <summary>
        /// Returns two rows per requested file that disagree on both length and retention, so no caller may reconcile them
        /// into one projection and no silent tie-break can produce a stable answer.
        /// </summary>
        public static UnusableFileProjectionRepository Duplicating() =>
            new(fileIds =>
            [
                .. fileIds.SelectMany(fileId => new UploadedFileListProjection[]
                {
                    new(fileId, 1, BlobRetentionState.Retained),
                    new(fileId, 2, BlobRetentionState.Deleted)
                })
            ]);

        /// <summary>Returns no rows at all, so a caller that requires one row per requested file cannot complete.</summary>
        public static UnusableFileProjectionRepository Incomplete() => new(_ => []);

        /// <summary>Fails the batch projection outright, carrying a provider detail that must never reach the caller.</summary>
        public static UnusableFileProjectionRepository Throwing() =>
            new(_ => throw new InvalidOperationException("provider-secret"));

        public Task<Int32> GetActivePendingReservationCountAsync(CancellationToken cancellationToken) => Task.FromResult(0);

        public Task<UploadedFileRecord?> GetAsync(Guid fileId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<UploadedFileListProjection>> GetListProjectionsAsync(IReadOnlyCollection<Guid> fileIds,
                                                                                       CancellationToken cancellationToken)
        {
            ProjectionCalls++;
            return Task.FromResult(_projection(fileIds));
        }

        public Task<UploadedFileStorageStats> GetStorageStatsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new UploadedFileStorageStats(0, 0));

        public Task ReleaseClaimAsync(Guid fileId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Guid> ReserveFileIdAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Boolean> TryClaimReservationAsync(Guid fileId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Boolean> TryCompleteReservationAsync(UploadedFileRecord record, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class TestApiFactory : WebApplicationFactory<Program>
    {
        public const String BootstrapTokenEnvironmentVariable = "SHADOWDROP_BOOTSTRAP_ADMIN_TOKEN";
        private const String AdminOperationsExposureEnvironmentVariable = "ShadowDrop__ApiExposure__EnableAdminOperations";

        private const String CleanupCronExpressionEnvironmentVariable = "ShadowDrop__Cleanup__CronExpression";
        private const String MetadataPathEnvironmentVariable = "ShadowDrop__Metadata__LiteDbPath";
        private const String PublicDownloadsExposureEnvironmentVariable = "ShadowDrop__ApiExposure__EnablePublicDownloads";
        private const String StorageRootEnvironmentVariable = "ShadowDrop__Storage__LocalRoot";
        private const String UploadMaxBytesEnvironmentVariable = "ShadowDrop__Upload__MaxBytes";
        private readonly String? _previousAdminOperationsExposure;
        private readonly String? _previousBootstrapToken;
        private readonly String? _previousCleanupCronExpression;
        private readonly String? _previousMetadataPath;
        private readonly String? _previousPublicDownloadsExposure;
        private readonly String? _previousStorageRoot;
        private readonly String? _previousUploadMaxBytes;
        private readonly String? _relativePathPrefix;
        private readonly String _temporaryRootDirectory;
        private readonly Boolean _useRelativePaths;
        private String? _resolvedRelativeRoot;

        public TestApiFactory(Boolean enableAdminOperations = true, Boolean enablePublicDownloads = true, Boolean withBootstrapToken = true,
                              Boolean useRelativePaths = false, String? cleanupCronExpression = null, Int64? uploadMaxBytes = null,
                              String? bootstrapToken = null)
        {
            _useRelativePaths = useRelativePaths;
            BootstrapToken = bootstrapToken ?? "test-bootstrap-token";
            EnableAdminOperations = enableAdminOperations;

            if (useRelativePaths)
            {
                _relativePathPrefix = $"reltest-{Guid.NewGuid():N}";
                _temporaryRootDirectory = String.Empty;
                MetadataDatabasePath = Path.Combine("data", _relativePathPrefix, "metadata", "shadowdrop.db");
                LocalStorageRoot = Path.Combine(_relativePathPrefix, "storage");
            }
            else
            {
                _temporaryRootDirectory = Path.Combine(AppContext.BaseDirectory, "artifacts", $"shadowdrop-api-tests-{Guid.NewGuid():N}");
                Directory.CreateDirectory(_temporaryRootDirectory);
                MetadataDatabasePath = Path.Combine(_temporaryRootDirectory, "metadata", "shadowdrop.db");
                LocalStorageRoot = Path.Combine(_temporaryRootDirectory, "storage");
            }

            _previousBootstrapToken = Environment.GetEnvironmentVariable(BootstrapTokenEnvironmentVariable);
            _previousMetadataPath = Environment.GetEnvironmentVariable(MetadataPathEnvironmentVariable);
            _previousStorageRoot = Environment.GetEnvironmentVariable(StorageRootEnvironmentVariable);
            _previousPublicDownloadsExposure = Environment.GetEnvironmentVariable(PublicDownloadsExposureEnvironmentVariable);
            _previousAdminOperationsExposure = Environment.GetEnvironmentVariable(AdminOperationsExposureEnvironmentVariable);
            _previousCleanupCronExpression = Environment.GetEnvironmentVariable(CleanupCronExpressionEnvironmentVariable);
            _previousUploadMaxBytes = Environment.GetEnvironmentVariable(UploadMaxBytesEnvironmentVariable);

            Environment.SetEnvironmentVariable(BootstrapTokenEnvironmentVariable, withBootstrapToken ? BootstrapToken : null);
            Environment.SetEnvironmentVariable(MetadataPathEnvironmentVariable, MetadataDatabasePath);
            Environment.SetEnvironmentVariable(StorageRootEnvironmentVariable, LocalStorageRoot);
            Environment.SetEnvironmentVariable(PublicDownloadsExposureEnvironmentVariable, enablePublicDownloads ? "true" : "false");
            Environment.SetEnvironmentVariable(AdminOperationsExposureEnvironmentVariable, enableAdminOperations ? "true" : "false");
            Environment.SetEnvironmentVariable(CleanupCronExpressionEnvironmentVariable, cleanupCronExpression);
            Environment.SetEnvironmentVariable(UploadMaxBytesEnvironmentVariable, uploadMaxBytes?.ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// The base address the factory assigns to every client it creates. Non-nullable, unlike
        /// <see cref="HttpClient.BaseAddress"/>, so call sites need no null-forgiving operator.
        /// </summary>
        public Uri BaseAddress => ClientOptions.BaseAddress;

        public String BootstrapToken { get; }

        public Boolean EnableAdminOperations { get; }

        public String LocalStorageRoot { get; }

        public String MetadataDatabasePath { get; }

        protected override void Dispose(Boolean disposing)
        {
            if (disposing)
            {
                if (_useRelativePaths && _relativePathPrefix is not null)
                {
                    try
                    {
                        var contentRoot = Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
                        _resolvedRelativeRoot = Path.Combine(contentRoot, _relativePathPrefix);
                    }
                    catch
                    {
                        // best-effort: Services may be inaccessible if startup failed
                    }
                }

                Environment.SetEnvironmentVariable(BootstrapTokenEnvironmentVariable, _previousBootstrapToken);
                Environment.SetEnvironmentVariable(MetadataPathEnvironmentVariable, _previousMetadataPath);
                Environment.SetEnvironmentVariable(StorageRootEnvironmentVariable, _previousStorageRoot);
                Environment.SetEnvironmentVariable(PublicDownloadsExposureEnvironmentVariable, _previousPublicDownloadsExposure);
                Environment.SetEnvironmentVariable(AdminOperationsExposureEnvironmentVariable, _previousAdminOperationsExposure);
                Environment.SetEnvironmentVariable(CleanupCronExpressionEnvironmentVariable, _previousCleanupCronExpression);
                Environment.SetEnvironmentVariable(UploadMaxBytesEnvironmentVariable, _previousUploadMaxBytes);
            }

            base.Dispose(disposing);

            if (!String.IsNullOrEmpty(_temporaryRootDirectory) && Directory.Exists(_temporaryRootDirectory))
            {
                Directory.Delete(_temporaryRootDirectory, true);
            }

            if (_resolvedRelativeRoot is not null && Directory.Exists(_resolvedRelativeRoot))
            {
                Directory.Delete(_resolvedRelativeRoot, true);
            }
        }
    }

    private sealed record UploadMetadataPayload(
        Guid FileId,
        String OriginalFileName,
        Int64 PlaintextLength,
        Int64 EncryptedLength,
        String ContentType,
        String EncryptionFormatVersion,
        String AlgorithmId,
        Int32 ChunkSize,
        Int64 ChunkCount,
        String KdfSalt,
        String? PlaintextSha256);

    private sealed record DirectHttpDownloadFixture(
        String ShareToken,
        Guid FileId,
        String KeyMaterialBase64,
        String WrongKeyMaterialBase64,
        Byte[] Plaintext);

    private sealed record CliDownloadExecutionResult(Int64 BytesWritten, CliDownloadMetadataContract ResponseMetadata);

    private sealed record CliDownloadFixture(
        Guid FileId,
        String KeyMaterialBase64,
        String KdfSaltBase64,
        Byte[] Plaintext);

    internal sealed record DirectHttpPayload(
        Byte[] Ciphertext,
        Byte[] Plaintext,
        Int32 ChunkSize,
        Int64 ChunkCount,
        String KdfSaltBase64,
        String KeyMaterialBase64,
        String WrongKeyMaterialBase64,
        String PlaintextSha256);
}
