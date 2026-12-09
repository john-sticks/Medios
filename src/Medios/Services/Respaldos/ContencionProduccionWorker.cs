namespace Medios.Services.Respaldos;

public sealed class ContencionProduccionWorker(IServiceScopeFactory scopes, IConfiguration configuration,
    EstadoContencionProduccionStore memoria, ILogger<ContencionProduccionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (configuration["Deployment:Environment"] != "Production") return;
        // En .NET 8, el inicio del host no debe esperar la primera consulta de red.
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var remoto = scope.ServiceProvider.GetRequiredService<ContencionProduccionService>();
                await remoto.ConsultarAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                memoria.MarcarNoDisponible();
                logger.LogWarning("No se pudo actualizar la contención en segundo plano ({Tipo}).", error.GetType().Name);
            }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
