// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Infrastructure;

using Chaos.Mongo;
using Chaos.Mongo.GridFS;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using NUnit.Framework;
using ShadowDrop.Api.Infrastructure.Mongo;
using System.Reflection;
using System.Runtime.Loader;

public sealed class MongoSerializationTests
{
    [TestCase(true)]
    [TestCase(false)]
    public void Registration_ShouldAcceptEitherOrder(Boolean gridFirst)
    {
        using var context = new SerializerContext();
        var configure = context.GetAction(nameof(Configure));
        var grid = context.GetAction(nameof(RegisterBucket));
        if (gridFirst)
        {
            grid();
        }

        configure();
        if (!gridFirst)
        {
            grid();
        }

        context.GetAction(nameof(Verify))();
    }

    [Test]
    public void Registration_ShouldRejectIncompatibleSerializerOnEveryCall()
    {
        using var context = new SerializerContext();
        context.GetAction(nameof(RegisterLegacy))();
        var configure = context.GetAction(nameof(Configure));
        configure.Should().Throw<InvalidOperationException>();
        configure.Should().Throw<InvalidOperationException>();
    }

    [Test]
    public async Task Registration_ShouldBlockConcurrentCallersUntilVerification()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var context = new SerializerContext();
        var configure = context.GetAction(nameof(Configure));
        var attempts = 0;
        context.SetVerificationBarrier(() =>
        {
            Interlocked.Increment(ref attempts);
            entered.TrySetResult();
            resume.Task.Wait(TimeSpan.FromSeconds(15)).Should().BeTrue();
        });

        var first = Task.Run(configure);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = Task.Run(() =>
            {
                started.SetResult();
                configure();
            });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            (await Task.WhenAny(second, Task.Delay(100))).Should().NotBeSameAs(second);
            resume.TrySetResult();
            await second;
        }
        finally
        {
            resume.TrySetResult();
            await first;
        }

        attempts.Should().Be(1);
        context.GetAction(nameof(Verify))();
    }

    private static void SetBarrier(Action barrier) => MongoSerialization.BeforeVerification = barrier;
    private static void Configure() => MongoSerialization.EnsureConfigured();
    private static void RegisterBucket() => new ServiceCollection().AddMongo("mongodb://localhost", "test").WithGridFS();
    private static void RegisterLegacy() => BsonSerializer.RegisterSerializer(new GuidSerializer(GuidRepresentation.CSharpLegacy));
    private static void Verify() => BsonSerializer.LookupSerializer<Guid>().Should().BeOfType<GuidSerializer>().Which.GuidRepresentation.Should().Be(GuidRepresentation.Standard);

    // Keep driver-wide serializer state local to one test.
    private sealed class SerializerContext : AssemblyLoadContext, IDisposable
    {
        private readonly Type _testType;

        public SerializerContext() : base(isCollectible: true)
        {
            var type = typeof(MongoSerializationTests);
            _testType = LoadFromAssemblyPath(type.Assembly.Location).GetType(type.FullName ?? throw new InvalidOperationException(), true)
                        ?? throw new InvalidOperationException();
        }

        public Action GetAction(String name) => (_testType.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)
                                                 ?? throw new MissingMethodException(name)).CreateDelegate<Action>();

        public void SetVerificationBarrier(Action barrier)
            => (_testType.GetMethod(nameof(SetBarrier), BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new MissingMethodException(nameof(SetBarrier))).CreateDelegate<Action<Action>>()(barrier);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            return assemblyName.Name is "ShadowDrop.Api" or "MongoDB.Bson" or "MongoDB.Driver" or "Chaos.Mongo" or "Chaos.Mongo.GridFS"
                ? LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, assemblyName.Name + ".dll"))
                : null;
        }

        public void Dispose() => Unload();
    }
}
