using AwesomeAssertions;
using Blueprint.Persistence;
using Marten;
using Marten.Exceptions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Blueprint.Marten.Tests;

/// <summary>
/// Issue #197: a concurrency conflict in a Marten save, because another request wrote first, used to escape the unit of
/// work as Marten's own exception, which the pipeline answered with a 500. <see cref="MartenUnitOfWork"/> raises a
/// <see cref="ConcurrencyConflictException"/> in its place, keeping Marten's as the cause.
/// </summary>
public class MartenUnitOfWorkConcurrencyConflictTests
{
    public static TheoryData<Exception> ConcurrencyConflicts => new()
    {
        new ConcurrencyException(typeof(Document), "DOC-1"),
        new DocumentAlreadyExistsException(new InvalidOperationException("duplicate key"), typeof(Document), "DOC-1"),

        // An event stream appended to with an expected version another request has moved past.
        new EventStreamUnexpectedMaxEventIdException("DOC-1", typeof(Document), 1, 2),
    };

    [Theory]
    [MemberData(nameof(ConcurrencyConflicts))]
    public async Task A_Marten_concurrency_failure_is_raised_as_a_ConcurrencyConflictException(Exception conflict)
    {
        var session = Substitute.For<IDocumentSession>();
        session.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(conflict);

        var save = () => new MartenUnitOfWork(session).SaveChangesAsync();

        var raised = (await save.Should().ThrowExactlyAsync<ConcurrencyConflictException>()).Which;
        raised.InnerException.Should().BeSameAs(conflict);

        // The problem's detail: what the caller can do, as PR #198's review asked, not what the store saw.
        raised.Message.Should().Be("The resource has been modified since it was retrieved. Refresh the resource and retry the operation.");
    }

    [Fact]
    public async Task Several_conflicts_in_one_batch_are_raised_as_one_ConcurrencyConflictException()
    {
        // Marten throws an AggregateException when more than one operation of the batch fails with a concurrency conflict.
        var conflicts = new AggregateException(
            new ConcurrencyException(typeof(Document), "DOC-1"),
            new ConcurrencyException(typeof(Document), "DOC-2"));
        var session = Substitute.For<IDocumentSession>();
        session.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(conflicts);

        var save = () => new MartenUnitOfWork(session).SaveChangesAsync();

        (await save.Should().ThrowExactlyAsync<ConcurrencyConflictException>())
            .Which.InnerException.Should().BeSameAs(conflicts);
    }

    [Fact]
    public async Task Any_other_failure_of_the_save_escapes_unchanged()
    {
        var failure = new InvalidOperationException("The database is down.");
        var session = Substitute.For<IDocumentSession>();
        session.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(failure);

        var save = () => new MartenUnitOfWork(session).SaveChangesAsync();

        (await save.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(failure);
    }

    [Fact]
    public async Task A_batch_holding_a_conflict_and_another_failure_escapes_unchanged()
    {
        // Not every failure in it is a clash another request caused, so it is not answered as one.
        var failures = new AggregateException(
            new ConcurrencyException(typeof(Document), "DOC-1"),
            new InvalidOperationException("The database is down."));
        var session = Substitute.For<IDocumentSession>();
        session.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(failures);

        var save = () => new MartenUnitOfWork(session).SaveChangesAsync();

        (await save.Should().ThrowAsync<AggregateException>()).Which.Should().BeSameAs(failures);
    }

    [Theory]
    [InlineData(PostgresErrorCodes.UniqueViolation, "events_pkey", true)]
    [InlineData(PostgresErrorCodes.UniqueViolation, "other_pkey", false)]
    [InlineData(PostgresErrorCodes.ForeignKeyViolation, "events_pkey", false)]
    public async Task A_bare_unique_violation_of_a_named_constraint_is_a_concurrency_conflict(string sqlState, string constraint, bool conflict)
    {
        // Raised by a command the save runs on the session's connection, rather than by Marten's batch.
        var failure = new PostgresException("refused", "ERROR", "ERROR", sqlState, schemaName: "ledger", constraintName: constraint);
        var session = Substitute.For<IDocumentSession>();
        session.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(failure);
        var services = new ServiceCollection().AddBlueprintMarten(static marten => marten.TreatUniqueViolationAsConcurrencyConflict("events_pkey")).BuildServiceProvider();

        var save = () => new MartenUnitOfWork(session, services).SaveChangesAsync();

        if (conflict)
        {
            (await save.Should().ThrowExactlyAsync<ConcurrencyConflictException>()).Which.InnerException.Should().BeSameAs(failure);
        }
        else
        {
            (await save.Should().ThrowExactlyAsync<PostgresException>()).Which.Should().BeSameAs(failure);
        }
    }

    [Theory]
    [InlineData("ledger", "events.pkey", true)]
    [InlineData("ledger.events", "pkey", false)]
    [InlineData("audit", "ledger.events.pkey", false)]
    [InlineData("audit", "events.pkey", false)]
    public async Task A_constraint_named_with_its_schema_matches_only_that_schema_and_constraint(string schema, string constraint, bool conflict)
    {
        // A schema-qualified registration used to be a "schema.constraint" string compared with the two joined by a dot,
        // so it matched another schema whose name and constraint's name joined the same way, such as
        // "ledger.events" + "pkey" for "ledger" + "events.pkey".
        var failure = new PostgresException("refused", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, schemaName: schema, constraintName: constraint);
        var session = Substitute.For<IDocumentSession>();
        session.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(failure);
        var services = new ServiceCollection().AddBlueprintMarten(static marten => marten.TreatUniqueViolationAsConcurrencyConflict("ledger", "events.pkey")).BuildServiceProvider();

        var save = () => new MartenUnitOfWork(session, services).SaveChangesAsync();

        if (conflict)
        {
            await save.Should().ThrowExactlyAsync<ConcurrencyConflictException>();
        }
        else
        {
            (await save.Should().ThrowExactlyAsync<PostgresException>()).Which.Should().BeSameAs(failure);
        }
    }

    [Theory]
    [InlineData("audit", "ledger.events_pkey", true)]
    [InlineData("ledger", "events_pkey", false)]
    public async Task A_constraint_named_alone_is_matched_by_its_whole_name_in_any_schema(string schema, string constraint, bool conflict)
    {
        // A dot in a name given alone is part of the constraint's name, never a schema.
        var failure = new PostgresException("refused", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, schemaName: schema, constraintName: constraint);
        var session = Substitute.For<IDocumentSession>();
        session.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(failure);
        var services = new ServiceCollection().AddBlueprintMarten(static marten => marten.TreatUniqueViolationAsConcurrencyConflict("ledger.events_pkey")).BuildServiceProvider();

        var save = () => new MartenUnitOfWork(session, services).SaveChangesAsync();

        if (conflict)
        {
            await save.Should().ThrowExactlyAsync<ConcurrencyConflictException>();
        }
        else
        {
            (await save.Should().ThrowExactlyAsync<PostgresException>()).Which.Should().BeSameAs(failure);
        }
    }

    [Fact]
    public async Task A_unique_violation_is_no_concurrency_conflict_for_a_unit_of_work_made_without_services()
    {
        var failure = new PostgresException("refused", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, constraintName: "events_pkey");
        var session = Substitute.For<IDocumentSession>();
        session.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(failure);

        var save = () => new MartenUnitOfWork(session).SaveChangesAsync();

        await save.Should().ThrowExactlyAsync<PostgresException>();
    }

    [Fact]
    public async Task The_tenancy_registration_takes_the_same_constraints()
    {
        var failure = new PostgresException("refused", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, schemaName: "ledger", constraintName: "events_pkey");
        var session = Substitute.For<IDocumentSession>();
        session.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(failure);
        var services = new ServiceCollection()
            .AddBlueprintMartenWithTenancy(static marten => marten.TreatUniqueViolationAsConcurrencyConflict("events_pkey"))
            .BuildServiceProvider();

        var save = () => new MartenUnitOfWork(session, services).SaveChangesAsync();

        await save.Should().ThrowExactlyAsync<ConcurrencyConflictException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void A_blank_constraint_name_is_refused(string name)
    {
        var register = () => new BlueprintMartenOptions().TreatUniqueViolationAsConcurrencyConflict(name);
        var registerInSchema = () => new BlueprintMartenOptions().TreatUniqueViolationAsConcurrencyConflict("ledger", name);

        register.Should().Throw<ArgumentException>();
        registerInSchema.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void A_blank_schema_name_is_refused(string schema)
    {
        var register = () => new BlueprintMartenOptions().TreatUniqueViolationAsConcurrencyConflict(schema, "events_pkey");

        register.Should().Throw<ArgumentException>();
    }

    /// <summary>A document type the conflicts name.</summary>
    public sealed class Document
    {
        /// <summary>Gets or sets the id.</summary>
        public string Id { get; set; } = string.Empty;
    }
}
