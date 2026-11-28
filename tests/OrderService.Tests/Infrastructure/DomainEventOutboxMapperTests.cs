using FluentAssertions;
using OrderService.Domain.SeedWork;
using OrderService.Domain.Events;
using OrderService.Infrastructure.Outbox;
using Shared.Messages;
using Xunit;

namespace OrderService.Tests.Infrastructure;

public class DomainEventOutboxMapperTests
{
    private record UnmappedEvent : IDomainEvent
    {
        public DateTime OccurredOn { get; } = DateTime.UtcNow;
    }

    [Fact]
    public void Map_StatusChanged_ProducesDueOrderStatusChangedRow()
    {
        var domainEvent = new OrderStatusChangedDomainEvent(7, "Pending", "Confirmed");

        var row = DomainEventOutboxMapper.Map(domainEvent)!;

        row.Type.Should().Be(nameof(OrderStatusChangedEvent));
        row.Payload.Should().Contain("\"OrderId\":\"7\"").And.Contain("\"NewStatus\":\"Confirmed\"");
        row.NextAttemptAtUtc.Should().Be(domainEvent.OccurredOn);
        row.Attempts.Should().Be(0);
    }

    [Fact]
    public void Map_EventWithoutIntegrationCounterpart_ReturnsNull()
    {
        DomainEventOutboxMapper.Map(new UnmappedEvent()).Should().BeNull();
    }
}
