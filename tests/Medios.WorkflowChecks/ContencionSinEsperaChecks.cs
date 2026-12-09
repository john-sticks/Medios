using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Medios.Controllers;
using Medios.Entities;
using Medios.Infrastructure.Middleware;
using Medios.Security;
using Medios.Services;
using Medios.Services.Respaldos;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

static class ContencionSinEsperaChecks
{
    public static async Task<int> RunAsync()
    {
        var checks = 0;
        void Check(bool ok, string caso) { if (!ok) throw new InvalidOperationException(caso); checks++; }
        var root = Directory.CreateTempSubdirectory("keryx-contencion-sin-espera-");
        try
        {
            var agente = Path.Combine(root.FullName, "agente.json");
            await File.WriteAllTextAsync(agente, JsonSerializer.Serialize(new
                { receiver = "https://medios.crmai.net.ar", token = new string('A', 64), secret = "prueba" }));
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Deployment:Environment"] = "Production", ["RetornoProduccion:AgenteConfig"] = agente,
                ["Operations:Directory"] = root.FullName
            }).Build();
            var protection = new EphemeralDataProtectionProvider();
            var reloj = new Reloj();
            var memoria = new EstadoContencionProduccionStore(config, protection, reloj);
            Check(memoria.EstadoLocal() is { Activa: true, Conocido: false }, "Sin antecedentes no se habilita acceso operativo");
            await memoria.GuardarAsync(false, default);
            memoria = new EstadoContencionProduccionStore(config, protection, reloj);
            Check(memoria.EstadoLocal() is { Activa: false, Conocido: false }, "Inicio en modo normal sin consultar test");
            using var handler = new Transporte();
            using var client = new HttpClient(handler);
            var remoto = new ContencionProduccionService(client, config, NullLogger<ContencionProduccionService>.Instance, memoria);
            var factory = new MemoriaFactory();
            using (var db = factory.Create())
            {
                db.AutorizacionesUsuario.Add(new AutorizacionUsuario
                    { Usuario = "medios", Rol = "MEDIOS", Estado = "aprobada", Activo = true });
                await db.SaveChangesAsync();
            }
            var autenticacion = new Autenticacion();
            using var services = new ServiceCollection().AddSingleton(remoto)
                .AddSingleton<ITempDataProvider, DatosTemporales>()
                .AddSingleton<ITempDataDictionaryFactory, TempDataDictionaryFactory>()
                .AddSingleton<IAuthenticationService>(autenticacion).BuildServiceProvider();
            LoginController Login()
            {
                var controller = new LoginController(new MockAuthService(), services,
                    new AuditoriaService(factory, new HttpContextAccessor()), new AutorizacionService(factory))
                    { ControllerContext = new()
                        {
                            HttpContext = new DefaultHttpContext { RequestServices = services },
                            RouteData = new Microsoft.AspNetCore.Routing.RouteData(),
                            ActionDescriptor = new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor()
                        } };
                controller.Url = new Microsoft.AspNetCore.Mvc.Routing.UrlHelper(controller.ControllerContext);
                return controller;
            }
            var worker = new ContencionProduccionWorker(services.GetRequiredService<IServiceScopeFactory>(), config,
                memoria, NullLogger<ContencionProduccionWorker>.Instance);
            using (worker)
            {
                // La consulta queda retenida hasta terminar la prueba: ninguna página debe esperarla.
                await worker.StartAsync(default).WaitAsync(TimeSpan.FromSeconds(2));
                await handler.Iniciada.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var pasadas = 0;
                var uso = new RetornoProduccionUso();
                var middleware = new ContencionProduccionMiddleware(_ => { Interlocked.Increment(ref pasadas); return Task.CompletedTask; });
                DefaultHttpContext Contexto(string metodo) => new()
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, "MEDIOS") }, "prueba")),
                    Request = { Path = "/Nota/Listado", Method = metodo }, Response = { Body = new MemoryStream() }
                };
                var paginas = Enumerable.Range(0, 50).Select(i => middleware.InvokeAsync(Contexto(i % 2 == 0 ? "GET" : "POST"), remoto, uso));
                await Task.WhenAll(paginas).WaitAsync(TimeSpan.FromSeconds(2));
                Check(pasadas == 50 && handler.Consultas == 1, "50 páginas y guardados no esperan ni multiplican la consulta remota pendiente");
                var login = Login();
                Check(login.Index() is ViewResult && login.ViewBag.ContencionActiva == false, "Pantalla de ingreso sin espera de red");
                Check(await login.Index("medios", "1234").WaitAsync(TimeSpan.FromSeconds(2)) is RedirectToActionResult
                    && autenticacion.Principal != null, "Login en modo normal no espera a test");
                Check(handler.Consultas == 1, "Ni GET ni POST de login realizan consultas a test");
                handler.Respuesta.SetResult(new(true, true, true));
                await handler.Finalizada.Task.WaitAsync(TimeSpan.FromSeconds(2));
                var limite = DateTimeOffset.UtcNow.AddSeconds(2);
                while (memoria.UltimoEstado() != true && DateTimeOffset.UtcNow < limite)
                    await Task.Delay(5);
                Check(memoria.UltimoEstado() == true, "La actualización en segundo plano persiste el estado confirmado");
                await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(2));
                Check(memoria.EstadoLocal() is { Activa: true, Conocido: true }, "El monitor actualiza el estado sin intervención de una página");
                var http = Contexto("POST");
                await middleware.InvokeAsync(http, remoto, uso);
                Check(http.Response.StatusCode == 423 && pasadas == 50, "Una contención detectada bloquea el siguiente guardado");
                memoria.MarcarNoDisponible();
                login = Login();
                Check(login.Index() is ViewResult && login.ViewBag.ContencionNoDisponible == true, "Contención activa sin test muestra indisponibilidad");
                autenticacion.Principal = null;
                Check(await login.Index("medios", "1234") is ViewResult && autenticacion.Principal == null,
                    "Contención activa sin test impide iniciar una sesión operativa");
                http = Contexto("POST");
                await middleware.InvokeAsync(http, remoto, uso);
                http.Response.Body.Position = 0;
                Check((await new StreamReader(http.Response.Body).ReadToEndAsync()).Contains("Contactar con el administrador"),
                    "Una escritura bloqueada informa contactar al administrador");
            }
            var trasReinicio = new EstadoContencionProduccionStore(config, protection, reloj);
            Check(trasReinicio.EstadoLocal() is { Activa: true, Conocido: false }, "Reinicio sin test conserva contención activa");
            memoria.Actualizar(new(true, true, true));
            reloj.Avanzar(TimeSpan.FromSeconds(31));
            Check(memoria.EstadoLocal() is { Activa: true, Conocido: false }, "Un monitor sin actualizar no deja un estado conocido indefinidamente");
            memoria.Actualizar(new(false, false, true));
            reloj.Avanzar(TimeSpan.FromSeconds(31));
            Check(memoria.EstadoLocal() is { Activa: false, Conocido: false }, "Estado normal vencido conserva el acceso sin depender de test");
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "contencion.protegido"), "inválido");
            Check(new EstadoContencionProduccionStore(config, protection).EstadoLocal() is { Activa: true, Conocido: false },
                "Un archivo de estado corrupto falla de forma cerrada");
            config["Deployment:Environment"] = "Test";
            Check(remoto.EstadoLocal() is { Activa: false, Conocido: true }, "El control productivo no afecta test");
            return checks;
        }
        finally { root.Delete(true); }
    }

    private sealed class Reloj : TimeProvider
    {
        private DateTimeOffset ahora = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => ahora;
        public void Avanzar(TimeSpan tiempo) => ahora += tiempo;
    }

    private sealed class Transporte : HttpMessageHandler
    {
        public int Consultas;
        public TaskCompletionSource<bool> Iniciada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<EstadoContencionRemota> Respuesta { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Finalizada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Consultas);
            Iniciada.TrySetResult(true);
            var estado = await Respuesta.Task.WaitAsync(ct);
            Finalizada.TrySetResult(true);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(estado) };
        }
    }

    private sealed class DatosTemporales : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class Autenticacion : IAuthenticationService
    {
        public ClaimsPrincipal? Principal;
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) => Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
        { Principal = principal; return Task.CompletedTask; }
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
    }
}
