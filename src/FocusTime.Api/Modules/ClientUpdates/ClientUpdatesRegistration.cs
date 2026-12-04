namespace FocusTime.Api.Modules.ClientUpdates;

public static class ClientUpdatesRegistration
{
    public static IServiceCollection AddClientUpdates(this IServiceCollection services)
    {
        services.AddOptions<ClientUpdateOptions>().BindConfiguration("ClientUpdates").ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<ICosUpdateSigner, CosUpdateSigner>();
        services.AddHttpClient<IUpdateMetadataReader, CosUpdateMetadataReader>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false
            })
            .RemoveAllLoggers();
        services.AddSingleton<PublishedUpdateCatalog>();
        return services;
    }
}
