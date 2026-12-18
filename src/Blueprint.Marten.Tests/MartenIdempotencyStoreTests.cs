using AwesomeAssertions;
using Blueprint.Idempotency;
using Blueprint.Marten.Idempotency;
using Marten;
using Marten.Schema;
using Marten.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Blueprint.Marten.Tests;

/// <summary>
/// Issue #203, with no database: the <see cref="IdempotencyRecord"/> document is conjoined, so each tenant's records are its
/// own, and its <see cref="IdempotencyRecord.ExpiresAt"/> is indexed, however the consumer builds its store; and a store
/// whose records would not be kept apart by tenant refuses to be used rather than mix them (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md).
/// </summary>
/// <remarks>
/// <see cref="MartenIdempotencyStorePostgresTests"/> proves the store's contract against a real PostgreSQL, which CI does
/// not provide: these are what CI runs.
/// </remarks>
public class MartenIdempotencyStoreTests
{
    [Fact]
    public async Task AddMartenIdempotencyStore_makes_a_store_configured_by_AddMarten_keep_each_tenants_records_apart_and_index_their_expiry()
    {
        var services = new ServiceCollection();
        services.AddMartenIdempotencyStore();
        await using var provider = services.BuildServiceProvider();

        var options = NewOptions();

        foreach (var configure in provider.GetServices<IConfigureMarten>())
        {
            configure.Configure(provider, options);
        }

        AssertConfigured(Mapping(options));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddBlueprintIdempotencyRecords_on_consumer_built_options_wins_over_a_policy_that_makes_every_document_single_tenanted(bool policyFirst)
    {
        // A legacy Blueprint consumer's shape: its own StoreOptions, whose policy makes every document that is not its own tenant-owned
        // kind single-tenanted, and which never sees what ConfigureMarten registers.
        var options = NewOptions();

        if (policyFirst)
        {
            options.Policies.ForAllDocuments(static mapping => mapping.TenancyStyle = TenancyStyle.Single);
            options.AddBlueprintIdempotencyRecords();
        }
        else
        {
            options.AddBlueprintIdempotencyRecords();
            options.Policies.ForAllDocuments(static mapping => mapping.TenancyStyle = TenancyStyle.Single);
        }

        AssertConfigured(Mapping(options));
    }

    [Fact]
    public void AddBlueprintIdempotencyRecords_twice_configures_the_record_once()
    {
        var options = NewOptions();

        options.AddBlueprintIdempotencyRecords().AddBlueprintIdempotencyRecords();

        var mapping = Mapping(options);
        mapping.DuplicatedFields.Should().ContainSingle(static field => field.ColumnName == "expires_at");
        mapping.IndexesFor("expires_at").Should().ContainSingle();
    }

    [Fact]
    public async Task A_store_whose_records_would_not_be_kept_apart_by_tenant_refuses_to_find_or_add_one()
    {
        // Options that never had the records configured: Marten maps the document single-tenanted, so one tenant's key
        // would be answered with, or clash with, another's.
        using var store = new DocumentStore(NewOptions());
        await using var session = store.LightweightSession("tenant-a");
        var idempotencyStore = new MartenIdempotencyStore(session, TimeProvider.System);

        var find = () => idempotencyStore.FindAsync("CreateWidget", "user-1", "key-1").AsTask();
        var add = () => idempotencyStore.Add(new IdempotencyRecord { Id = IdempotencyRecord.CreateId("CreateWidget", "user-1", "key-1") });

        (await find.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*AddBlueprintIdempotencyRecords*");
        add.Should().Throw<InvalidOperationException>().WithMessage("*AddBlueprintIdempotencyRecords*");
        session.PendingChanges.Operations().Should().BeEmpty("nothing is queued to be written alongside another tenant's records");
    }

    [Fact]
    public async Task A_store_made_conjoined_by_a_blanket_policy_but_without_the_expires_at_column_is_refused()
    {
        // Conjoined, but not by AddBlueprintIdempotencyRecords(): the duplicated expires_at column the replacement delete
        // and the cleanup need is missing.
        var options = NewOptions();
        options.Policies.AllDocumentsAreMultiTenanted();
        using var store = new DocumentStore(options);
        await using var session = store.LightweightSession("tenant-a");
        var idempotencyStore = new MartenIdempotencyStore(session, TimeProvider.System);

        var find = () => idempotencyStore.FindAsync("CreateWidget", "user-1", "key-1").AsTask();

        (await find.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*expires_at*AddBlueprintIdempotencyRecords()*");
    }

    private static StoreOptions NewOptions()
    {
        var options = new StoreOptions();

        // Never connected to: building the store and opening a session touch no database.
        options.Connection("Host=localhost;Database=blueprint_unused");

        return options;
    }

    private static IDocumentType Mapping(StoreOptions options)
    {
        using IDocumentStore store = new DocumentStore(options);

        return store.Options.FindOrResolveDocumentType(typeof(IdempotencyRecord));
    }

    private static void AssertConfigured(IDocumentType mapping)
    {
        mapping.TenancyStyle.Should().Be(TenancyStyle.Conjoined);
        mapping.IndexesFor("expires_at").Should().NotBeEmpty("the expired records are found by it, to be replaced or deleted");
    }
}
