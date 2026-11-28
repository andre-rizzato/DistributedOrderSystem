using FluentAssertions;
using OrderService.Infrastructure.Messaging;
using Xunit;

namespace OrderService.Tests.Infrastructure;

public class OutboxDispatcherRetryDelayTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 5)]
    [InlineData(2, 10)]
    [InlineData(3, 20)]
    [InlineData(6, 160)]
    [InlineData(7, 300)]   // 320s capped at 5 min
    [InlineData(50, 300)]  // no overflow for absurd counts
    public void GetRetryDelay_DoublesFrom5Seconds_CappedAt5Minutes(int failedAttempts, int expectedSeconds)
    {
        OutboxDispatcherService.GetRetryDelay(failedAttempts)
            .Should().Be(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Fact]
    public void TotalRetryWindow_BeforeDeadLetter_IsAtLeast15Minutes()
    {
        // A message is dead-lettered on its MaxAttempts-th failure; the delays before it are
        // attempts 1..MaxAttempts-1. A Kafka outage shorter than this never loses an event.
        var window = Enumerable.Range(1, OutboxDispatcherService.MaxAttempts - 1)
            .Select(OutboxDispatcherService.GetRetryDelay)
            .Aggregate(TimeSpan.Zero, (sum, d) => sum + d);

        window.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(15));
    }
}
