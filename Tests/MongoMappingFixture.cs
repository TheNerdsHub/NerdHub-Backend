using NerdHub.Models;

namespace NerdHub.Tests;

/// <summary>
/// Applies the production Mongo conventions once per test run. Without this, tests would
/// serialize with default (PascalCase) element names and happily "pass" against a contract
/// the running service never produces.
/// </summary>
public sealed class MongoMappingFixture
{
    public MongoMappingFixture() => MongoMapping.Register();
}

[CollectionDefinition("mongo-mapping")]
public sealed class MongoMappingCollection : ICollectionFixture<MongoMappingFixture>;
