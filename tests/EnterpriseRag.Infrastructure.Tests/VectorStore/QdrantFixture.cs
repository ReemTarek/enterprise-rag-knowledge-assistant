using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace EnterpriseRag.Infrastructure.Tests.VectorStore;

/// <summary>
/// One real Qdrant per test run (Testcontainers, pinned image, no secrets, random host port bound to loopback by the
/// Docker engine default). The tag matches <c>docker-compose.yml</c> (<c>scripts/compose-config.test.mjs</c> pins that one).
/// </summary>
public sealed class QdrantFixture : IAsyncLifetime
{
    public const string Image = "qdrant/qdrant:v1.20.4-unprivileged";

    private readonly IContainer _container = new ContainerBuilder(Image)
        .WithPortBinding(6333, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(6333).ForPath("/readyz")))
        .Build();

    public Uri BaseUri => new($"http://{_container.Hostname}:{_container.GetMappedPublicPort(6333)}/");

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[CollectionDefinition(Name)]
public sealed class QdrantCollection : ICollectionFixture<QdrantFixture>
{
    public const string Name = "Qdrant";
}
