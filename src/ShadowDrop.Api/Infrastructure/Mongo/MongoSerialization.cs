// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Api.Infrastructure.Mongo;

using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;

internal static class MongoSerialization
{
    private static readonly Lazy<Boolean> Configured = new(RegisterAndVerify);

    // Tests install a barrier only in their isolated assembly load context.
    internal static Action? BeforeVerification { private get; set; }

    public static void EnsureConfigured() => _ = Configured.Value;

    private static Boolean RegisterAndVerify()
    {
        const String error = "ShadowDrop requires the Standard BSON GUID representation.";
        try
        {
            BsonSerializer.TryRegisterSerializer(new GuidSerializer(GuidRepresentation.Standard));
        }
        catch (BsonSerializationException exception)
        {
            throw new InvalidOperationException(error, exception);
        }

        BeforeVerification?.Invoke();
        if (BsonSerializer.LookupSerializer<Guid>() is not GuidSerializer { GuidRepresentation: GuidRepresentation.Standard })
        {
            throw new InvalidOperationException(error);
        }

        return true;
    }
}
