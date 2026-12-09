using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Medios.Services.Respaldos;

public sealed class EstadoContencionProduccionStore(IConfiguration configuration, IDataProtectionProvider protection,
    TimeProvider? timeProvider = null)
{
    public SemaphoreSlim Consulta { get; } = new(1, 1);
    private readonly object sync = new();
    private readonly TimeProvider reloj = timeProvider ?? TimeProvider.System;
    private EstadoContencionRemota? actual;
    private DateTimeOffset actualizadoUtc;

    // No espera la consulta remota ni su semáforo. El archivo se lee una sola vez al arrancar.
    public EstadoContencionRemota EstadoLocal()
    {
        lock (sync)
        {
            if (actual == null)
            {
                bool activa;
                try { activa = UltimoEstado() ?? true; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException
                    or System.Security.Cryptography.CryptographicException or JsonException)
                { activa = true; }
                actual = new(activa, false, false);
            }
            return reloj.GetUtcNow() - actualizadoUtc > TimeSpan.FromSeconds(30)
                ? actual with { Conocido = false } : actual;
        }
    }

    public void Actualizar(EstadoContencionRemota estado)
    {
        lock (sync)
        {
            actual = estado;
            actualizadoUtc = reloj.GetUtcNow();
        }
    }

    public EstadoContencionRemota MarcarNoDisponible()
    {
        lock (sync)
        {
            var anterior = EstadoLocal();
            actual = new(anterior.Activa, false, false);
            return actual;
        }
    }
    private IDataProtector Protector => protection.CreateProtector("Keryx.Production.Containment.v1");
    private string Archivo => Path.Combine(configuration["Operations:Directory"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".aspnet", "DataProtection-Keys", "operacion"), "contencion.protegido");
    private sealed record Confirmacion(bool Activa, DateTimeOffset ConfirmadaUtc);

    public bool? UltimoEstado()
    {
        if (!File.Exists(Archivo)) return null;
        return JsonSerializer.Deserialize<Confirmacion>(Protector.Unprotect(File.ReadAllText(Archivo)))?.Activa;
    }

    public async Task GuardarAsync(bool activa, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Archivo)!);
        var temporal = Archivo + ".tmp";
        await File.WriteAllTextAsync(temporal,
            Protector.Protect(JsonSerializer.Serialize(new Confirmacion(activa, DateTimeOffset.UtcNow))), ct);
        RespaldoStore.Privado(temporal);
        File.Move(temporal, Archivo, true);
    }
}
