// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Infrastructure;

using NUnit.Framework;

[TestFixture]
public sealed class MinimumSupportedMongoStandalonePersistenceIntegrationTests : MongoPersistenceIntegrationTests
{
    [Test]
    public Task GridFsAbort_ShouldRetainClaimWhenChunkCleanupTimesOut() => VerifyFailedAbortAsync();

    protected override String MongoImage => MongoDbTestImages.MinimumSupported;
}
