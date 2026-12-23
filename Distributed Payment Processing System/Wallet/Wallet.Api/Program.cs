using System.Text.Json.Serialization;
using Npgsql;
using Wallet.Api;
using Wallet.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("WalletDatabase")
    ?? throw new InvalidOperationException("Строка подключения WalletDatabase не найдена.");

var serviceKey = builder.Configuration["Wallet:ServiceKey"];
if (string.IsNullOrWhiteSpace(serviceKey) || serviceKey.Length < 32)
    throw new InvalidOperationException("Задайте Wallet__ServiceKey длиной не менее 32 символов.");

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connectionString));
builder.Services.AddSingleton<PostgresWalletStore>();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();

var app = builder.Build();
app.UseExceptionHandler();
app.UseMiddleware<ServiceKeyMiddleware>(serviceKey);
await app.Services.GetRequiredService<PostgresWalletStore>().InitializeAsync();
app.MapGet("/health", () => Results.Ok(new { status = "up" }));
app.MapWalletEndpoints();

await app.RunAsync();

public partial class Program { }
