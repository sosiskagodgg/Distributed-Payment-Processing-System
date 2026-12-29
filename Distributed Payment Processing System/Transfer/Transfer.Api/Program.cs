using Transfer.Application;
using Transfer.Infrastructure;
using Transfer.Infrastructure.Persistence;
using Transfer.Infrastructure.Persistence.Outbox;
using Transfer.Infrastructure.Messaging;
using Transfer.Api;
using Transfer.Api.Authentication;
using Transfer.Application.Common;
using Transfer.Infrastructure.Authentication;
using Transfer.Infrastructure.Wallet;
using Transfer.Application.Transfers.Processing;



var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, CurrentUser>();
builder.Services.AddSingleton<IAccountAccessService>(new ConfiguredAccountAccessService(builder.Configuration));

var connectionString = builder.Configuration
    .GetConnectionString("TransferDatabase")
    ?? throw new InvalidOperationException(
        "Строка подключения TransferDatabase не найдена.");


builder.Services.AddApplication();
builder.Services.AddInfrastructure(connectionString);

var walletBaseUrl = builder.Configuration["Wallet:BaseUrl"];
var walletServiceKey = builder.Configuration["Wallet:ServiceKey"];
if (walletBaseUrl is not null || walletServiceKey is not null)
{
    builder.Services.AddWalletClient(walletBaseUrl, walletServiceKey);
    builder.Services.AddScoped<TransferProcessor>();
    builder.Services.AddHostedService<TransferProcessingWorker>();
}

var kafkaBootstrapServers = builder.Configuration["Kafka:BootstrapServers"];
if (kafkaBootstrapServers is not null)
{
    builder.Services.AddTransferKafka(kafkaBootstrapServers,
        builder.Configuration["Kafka:Topic"] ?? "transfer.status.v1",
        builder.Configuration.GetValue("Kafka:BatchSize", 100));
    builder.Services.AddHostedService<TransferOutboxWorker>();
}

builder.Services.AddJwtAuthentication(builder.Configuration, builder.Environment.IsDevelopment());
builder.Services.AddAuthorization();


var app = builder.Build();

await using(var scope = app.Services.CreateAsyncScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<TransferDbContext>();
    await dbContext.Database.EnsureCreatedAsync();
    await TransferOutboxSchema.EnsureCreatedAsync(dbContext);
}
app.UseAuthentication();
app.UseAuthorization();
app.MapTransferEndpoints();


app.Run();
