using AwesomeAssertions;
using Blueprint.Authorization;
using Blueprint.Idempotency;
using Blueprint.Persistence;
using Blueprint.Runtime.Exec;
using Blueprint.SourceGenerator.Tests.Integration.Generators.OperationDescriptors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Blueprint.SourceGenerator.Tests.Integration.Generators.Pipelines;

/// <summary>
/// Issue #203: how long a record answers a repeat of its key is the operation's <c>RetainForHours</c> when it sets one,
/// else the store-wide <see cref="IdempotencyOptions.Retention"/>, else a day (docs/adr/2026-12-01-replaying-a-repeated-request-from-an-idempotency-store.md, D8).
/// </summary>
public class IdempotencyRetentionTests
{
    private static readonly DateTimeOffset _now = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public void A_record_expires_a_day_after_it_was_made_when_nothing_sets_the_retention()
    {
        var expiry = RecordExpiry(retainForHours: 0, configure: null);

        expiry.Should().Be(_now.AddHours(24));
    }

    [Fact]
    public void A_record_expires_after_the_store_wide_retention_when_the_operation_sets_none()
    {
        var expiry = RecordExpiry(retainForHours: 0, configure: static options => options.Retention = TimeSpan.FromHours(6));

        expiry.Should().Be(_now.AddHours(6));
    }

    [Fact]
    public void A_record_expires_after_the_operations_retain_for_hours_whatever_the_store_wide_retention_is()
    {
        var expiry = RecordExpiry(retainForHours: 72, configure: static options => options.Retention = TimeSpan.FromHours(6));

        expiry.Should().Be(_now.AddHours(72));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void A_store_wide_retention_that_is_not_positive_is_refused(int hours)
    {
        var expiry = () => RecordExpiry(retainForHours: 0, configure: options => options.Retention = TimeSpan.FromHours(hours));

        expiry.Should().Throw<InvalidOperationException>().WithMessage("*Retention*");
    }

    private static DateTimeOffset RecordExpiry(int retainForHours, Action<IdempotencyOptions>? configure)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => Substitute.For<IUnitOfWork>());
        services.AddSingleton<TimeProvider>(new FixedTimeProvider(_now));
        IdempotencyRecord? added = null;
        var store = Substitute.For<IIdempotencyStore>();
        store.When(s => s.Add(Arg.Any<IdempotencyRecord>())).Do(call => added = call.Arg<IdempotencyRecord>());
        services.AddScoped(_ => store);

        if (configure is not null)
        {
            services.Configure(configure);
        }

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var app = new IntegrationTestBlueprintApp();
        var user = Substitute.For<IUserAuthorisationContext>();
        user.Id.Returns("user-1");

        var context = new ApiOperationContext(scope.ServiceProvider, app, app.FindOperation(typeof(CreateIdempotentWidgetCommand)), CancellationToken.None)
        {
            Operation = new CreateIdempotentWidgetCommand { IdempotencyKey = Blueprint.Idempotency.IdempotencyKey.Parse("key-1") },
            HttpContext = new DefaultHttpContext(),
            UserAuthorisationContext = user,
        };

        var request = retainForHours == 0
            ? PipelineHelpers.CreateIdempotentRequest(context, Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), "IdempotencyKey")
            : PipelineHelpers.CreateIdempotentRequest(context, Blueprint.Idempotency.IdempotencyKey.Parse("key-1"), "IdempotencyKey", retainForHours);

        PipelineHelpers.AddIdempotencyRecord(context, request!, new NoResultOperationResult());

        return added!.ExpiresAt;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            return now;
        }
    }
}
