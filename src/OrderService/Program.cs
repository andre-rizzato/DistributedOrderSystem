using Scalar.AspNetCore;
using Microsoft.EntityFrameworkCore;
using OrderService.Infrastructure.Data;
using OrderService.Infrastructure.Repositories;
using OrderService.Infrastructure.Messaging;
using OrderService.Infrastructure.Configuration;
using OrderService.Domain.Interfaces;
using OrderService.Application.Services;

var builder = WebApplication.CreateBuilder(args);

// ── Presentation ──
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddOpenApi();

// ── Infrastructure: Configuration ──
builder.Services.Configure<KafkaSettings>(builder.Configuration.GetSection("Kafka"));

// ── Infrastructure: Database (EF Core + PostgreSQL) ──
builder.Services.AddDbContext<OrderContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("OrderDb")));

// ── Infrastructure: Repository (implements the Domain layer's interface) ──
builder.Services.AddScoped<IOrderRepository, OrderRepository>();

// ── Infrastructure: Messaging (Kafka) ──
builder.Services.AddSingleton<IOrderEventProducer, OrderEventProducer>();

// Transactional outbox dispatcher: publishes the rows OrderContext.SaveChangesAsync writes
// from domain events (OrderCreatedEvent, OrderStatusChangedEvent), with backoff and dead-lettering.
builder.Services.AddHostedService<OutboxDispatcherService>();

// /health - Degraded when the outbox has dead-lettered or overdue messages.
builder.Services.AddHealthChecks()
    .AddCheck<OutboxHealthCheck>("outbox");

// Saga participant: applies InventoryService's reservation outcome (Confirmed/Cancelled).
builder.Services.AddHostedService<InventoryReservationResultConsumer>();

// ── Application: Application service ──
builder.Services.AddScoped<IOrderApplicationService, OrderApplicationService>();

// CORS
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyOrigin()
              .AllowAnyMethod()
              .AllowAnyHeader();
    });
});

var app = builder.Build();

// Configure the HTTP request pipeline
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

app.UseCors();
app.MapControllers();
app.MapHealthChecks("/health");

// Apply pending EF Core migrations. (EnsureCreated would skip them: it never alters a
// database that already exists, so schema changes like the outbox columns would be missed.)
using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<OrderContext>();
    context.Database.Migrate();
}

app.Run();
