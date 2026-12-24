using Microsoft.Extensions.DependencyInjection;
using Transfer.Application.Abstractions.Wallet;

namespace Transfer.Infrastructure.Wallet;

public static class WalletClientRegistration
{
    public static IServiceCollection AddWalletClient(this IServiceCollection services, string? baseUrl, string? serviceKey)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Wallet URL must be an HTTPS origin or local HTTP origin.", nameof(baseUrl));
        if (string.IsNullOrWhiteSpace(serviceKey) || serviceKey.Length < 32)
            throw new ArgumentException("Wallet service key must be at least 32 characters.", nameof(serviceKey));

        services.AddHttpClient<IWalletClient, WalletHttpClient>(client =>
        {
            client.BaseAddress = uri;
            client.Timeout = TimeSpan.FromSeconds(5);
            client.DefaultRequestHeaders.Add("X-Wallet-Service-Key", serviceKey);
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });

        return services;
    }
}
