using System.Runtime.CompilerServices;
using NerdHub.Models;

namespace NerdHub.Tests;

/// <summary>
/// Applies the production Mongo conventions once per test run. Without this, tests would
/// serialize with default (PascalCase) element names and happily "pass" against a contract
/// the running service never produces.
/// </summary>
internal static class MongoMappingFixture
{
    // Collections can start in parallel. Install the conventions before any
    // test (including a fixture that only renders a BSON update) freezes a map.
    [ModuleInitializer]
    internal static void Initialize() => MongoMapping.Register();
}

[CollectionDefinition("mongo-mapping")]
public sealed class MongoMappingCollection;
