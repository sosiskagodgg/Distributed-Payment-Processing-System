using System.Security.Cryptography;
using System.Text;

namespace Wallet.Api;

public sealed class ServiceKeyMiddleware(RequestDelegate next, string serviceKey)
{
    private readonly byte[] _expected = Encoding.UTF8.GetBytes(serviceKey);

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path == "/health")
        {
            await next(context);
            return;
        }

        if (!context.Request.Headers.TryGetValue("X-Wallet-Service-Key", out var values)
            || values.Count != 1
            || !CryptographicOperations.FixedTimeEquals(_expected, Encoding.UTF8.GetBytes(values[0] ?? "")))
        {
            await Results.Unauthorized().ExecuteAsync(context);
            return;
        }

        await next(context);
    }
}
