using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Radzen;
using SIGO.Components.Pages.Obras;
using SIGO.Components.Shared;
using SIGO.Models;
using SIGO.Models.ViewModels;
using SIGO.Services;

namespace SIGO.Tests;

/// <summary>
/// El Director en el módulo de Obras: ve la ficha de las obras que tiene asignadas y les
/// gestiona las prórrogas; nada de estructuras, certificados, ponderación ni ABM.
/// </summary>
public class ObraDirectorTests(LocalDbFixture fx) : IClassFixture<LocalDbFixture>
{
    private readonly string cuenta = $@"TEST\dir{Guid.NewGuid():N}";

    private FakeCurrentUser Usuario(params string[] roles) => new(roles) { UserId = cuenta };

    private ObraService Svc(params string[] roles) => new(new TestDbFactory(fx.Options), Usuario(roles));

    /// <summary>Una obra asignada al director de la prueba y otra ajena, ambas con estructura y tabla.</summary>
    private async Task<(Obra Propia, Obra Ajena)> CrearObrasAsync()
    {
        await using var db = fx.CrearContexto();
        var director = new Usuario { WindowsUser = cuenta, Nombre = "Directora" };
        Obra Nueva(string nombre, Usuario? asignado) => new()
        {
            Nombre = $"{nombre} {Guid.NewGuid():N}", NumeroLicitacion = "LP DIR", PresupuestoOficial = 1000m,
            FechaFinalContrato = new DateTime(2030, 6, 30), DirectorUsuario = asignado,
            EstructurasCostos = [new EstructuraCostos { Nombre = "Estructura reservada" }],
            TablasPonderacion = [new TablaPonderacion { Nombre = "Tabla reservada" }],
            Prorrogas = [new ProrrogaObra
            {
                Numero = 1, FechaFinAnterior = new DateTime(2030, 1, 31), FechaFinNueva = new DateTime(2030, 6, 30)
            }]
        };
        var propia = Nueva("Propia", director);
        var ajena = Nueva("Ajena", null);
        db.Obras.AddRange(propia, ajena);
        await db.SaveChangesAsync();
        return (propia, ajena);
    }

    [Fact]
    public async Task Listar_ElDirectorVeSoloSusObras()
    {
        var (propia, ajena) = await CrearObrasAsync();

        Assert.Equal([propia.Id], (await Svc(Roles.Director).ListarAsync()).Select(o => o.Id));
        // Gerente y Presupuesto dan alcance total en Planificación, no en Obras.
        Assert.Equal([propia.Id], (await Svc(Roles.Director, Roles.Gerente).ListarAsync()).Select(o => o.Id));

        var todas = (await Svc(Roles.Director, Roles.CCyR).ListarAsync()).Select(o => o.Id).ToList();
        Assert.Contains(propia.Id, todas);
        Assert.Contains(ajena.Id, todas);
    }

    [Fact]
    public async Task Detalle_ElDirectorRecibeFichaYProrrogasSinEstructurasNiTablas()
    {
        var (propia, ajena) = await CrearObrasAsync();

        var vm = await Svc(Roles.Director).ObtenerDetalleAsync(propia.Id);
        Assert.NotNull(vm);
        Assert.Equal(propia.Nombre, vm.Nombre);
        Assert.Equal("Directora", vm.DirectorNombre);
        Assert.Single(vm.Prorrogas);
        Assert.Empty(vm.EstructurasCostos);
        Assert.Empty(vm.TablasPonderacion);

        Assert.Null(await Svc(Roles.Director).ObtenerDetalleAsync(ajena.Id));

        var completo = await Svc(Roles.CCyR).ObtenerDetalleAsync(ajena.Id);
        Assert.Single(completo!.EstructurasCostos);
        Assert.Single(completo.TablasPonderacion);
    }

    [Fact]
    public async Task AgregarProrroga_ElDirectorSoloEnSusObras()
    {
        var (propia, ajena) = await CrearObrasAsync();
        NuevaProrrogaVM Nueva(int obraId) => new() { ObraId = obraId, FechaFinNueva = new DateTime(2030, 12, 31) };

        await Svc(Roles.Director).AgregarProrrogaAsync(Nueva(propia.Id));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Svc(Roles.Director).AgregarProrrogaAsync(Nueva(ajena.Id)));
        Assert.Contains("no está asignada", ex.Message);
        // Los demás roles de planificación no registran prórrogas, aunque la obra sea suya.
        var sinRol = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Svc(Roles.Gerente, Roles.Presupuesto).AgregarProrrogaAsync(Nueva(propia.Id)));
        Assert.Contains("no tiene permiso", sinRol.Message);

        await using var db = fx.CrearContexto();
        Assert.Equal(new DateTime(2030, 12, 31), (await db.Obras.SingleAsync(o => o.Id == propia.Id)).FechaFinalContrato);
        Assert.Equal(2, await db.ProrrogasObra.CountAsync(p => p.ObraId == propia.Id));
        Assert.Equal(new DateTime(2030, 6, 30), (await db.Obras.SingleAsync(o => o.Id == ajena.Id)).FechaFinalContrato);
        Assert.Equal(1, await db.ProrrogasObra.CountAsync(p => p.ObraId == ajena.Id));
    }

    [Fact]
    public async Task ModificarYEliminarProrroga_ElDirectorSoloEnSusObras()
    {
        var (propia, ajena) = await CrearObrasAsync();
        var svc = Svc(Roles.Director);
        async Task<EditarProrrogaVM> EditarAsync(int obraId)
        {
            var p = (await Svc(Roles.CCyR).ObtenerDetalleAsync(obraId))!.Prorrogas.Single();
            return new() { Id = p.Id, FechaFinNueva = new DateTime(2030, 8, 31), RowVersion = p.RowVersion };
        }

        var deAjena = await EditarAsync(ajena.Id);
        foreach (var accion in new Func<Task>[]
                 { () => svc.ModificarProrrogaAsync(deAjena), () => svc.EliminarProrrogaAsync(deAjena.Id, deAjena.RowVersion) })
            Assert.Contains("no está asignada", (await Assert.ThrowsAsync<InvalidOperationException>(accion)).Message);

        var dePropia = await EditarAsync(propia.Id);
        var gerente = Svc(Roles.Gerente);
        foreach (var accion in new Func<Task>[]
                 { () => gerente.ModificarProrrogaAsync(dePropia), () => gerente.EliminarProrrogaAsync(dePropia.Id, dePropia.RowVersion) })
            Assert.Contains("no tiene permiso", (await Assert.ThrowsAsync<InvalidOperationException>(accion)).Message);

        await svc.ModificarProrrogaAsync(dePropia);
        Assert.Equal(new DateTime(2030, 8, 31), (await svc.ObtenerDetalleAsync(propia.Id))!.FechaFinalContrato);
        dePropia = await EditarAsync(propia.Id); // la fila cambió: token nuevo
        Assert.True(await svc.EliminarProrrogaAsync(dePropia.Id, dePropia.RowVersion));
        Assert.Equal(new DateTime(2030, 1, 31), (await svc.ObtenerDetalleAsync(propia.Id))!.FechaFinalContrato);

        var intacta = (await Svc(Roles.CCyR).ObtenerDetalleAsync(ajena.Id))!;
        Assert.Single(intacta.Prorrogas);
        Assert.Equal(new DateTime(2030, 6, 30), intacta.FechaFinalContrato);
    }

    [Fact]
    public async Task ElDirectorNoCreaNiModificaNiEliminaObras()
    {
        var (propia, _) = await CrearObrasAsync();
        var svc = Svc(Roles.Director);
        var vm = (await Svc(Roles.CCyR).ObtenerAsync(propia.Id))!;

        foreach (var accion in new Func<Task>[]
                 {
                     () => svc.CrearAsync(vm),
                     () => svc.ActualizarAsync(vm),
                     () => svc.EliminarAsync(propia.Id, vm.RowVersion)
                 })
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(accion);
            Assert.Contains("no tiene permiso", ex.Message);
        }
    }

    [Fact]
    public void Paginas_ElDirectorSoloEntraAObrasYPlanificacion()
    {
        // Lista cerrada: darle otra página o descarga al Director tiene que ser a propósito.
        var permitidas = typeof(Roles).Assembly.GetTypes()
            .Where(t => t.GetCustomAttributes<AuthorizeAttribute>()
                .Any(a => a.Roles?.Split(',').Contains(Roles.Director) == true))
            .Select(t => t.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(["ObraDetails", "ObrasList", "PlanificacionEditar", "PlanificacionExportController", "PlanificacionList"],
            permitidas);
    }

    [Fact]
    public async Task Ficha_ElDirectorVeDatosYProrrogasYNadaMas()
    {
        var (propia, ajena) = await CrearObrasAsync();
        // El «Editar» de la cabecera (la obra) va con texto; el de cada prórroga es solo ícono.
        string[] reservado = [">Editar<", "Estructuras de Costos", "Certificados de Avance", "Tabla de Ponderación",
                              "Estructura reservada", "Tabla reservada"];

        var director = await RenderAsync<ObraDetails>(Usuario(Roles.Director), propia.Id);
        Assert.Contains("Datos del Expediente", director);
        Assert.Contains("Prórrogas de plazo", director);
        Assert.Contains("Agregar prórroga", director);
        Assert.Contains("Editar prórroga N°1", director);
        Assert.Contains("Eliminar prórroga N°1", director);
        Assert.All(reservado, texto => Assert.DoesNotContain(texto, director));

        Assert.Contains("No se encontró la obra", await RenderAsync<ObraDetails>(Usuario(Roles.Director), ajena.Id));

        // Los mismos textos sí están para CCyR (si no, lo de arriba no probaría nada).
        var ccyr = await RenderAsync<ObraDetails>(Usuario(Roles.CCyR), propia.Id);
        Assert.All(reservado, texto => Assert.Contains(texto, ccyr));
    }

    [Fact]
    public async Task Listado_ElDirectorNoTieneAltaNiExcel()
    {
        await CrearObrasAsync();

        var director = await RenderAsync<ObrasList>(Usuario(Roles.Director));
        Assert.DoesNotContain("Nueva Obra", director);
        Assert.DoesNotContain("Exportar Excel", director);

        var ccyr = await RenderAsync<ObrasList>(Usuario(Roles.CCyR));
        Assert.Contains("Nueva Obra", ccyr);
        Assert.Contains("Exportar Excel", ccyr);

        // Sin obras asignadas, el vacío le dice qué pedir.
        var sinObras = new FakeCurrentUser(Roles.Director) { UserId = @"TEST\sin-obras" };
        Assert.Contains("No tenés obras asignadas", await RenderAsync<ObrasList>(sinObras));
    }

    /// <summary>HTML de una página con el usuario indicado (render estático, sin circuito).</summary>
    private async Task<string> RenderAsync<TPagina>(ICurrentUser usuario, int? id = null) where TPagina : IComponent
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRadzenComponents();
        services.AddSingleton<NavigationManager, NavegacionFalsa>();
        services.AddSingleton<IJSRuntime, JsFalso>();
        services.AddSingleton(usuario);
        services.AddSingleton(new ObraService(new TestDbFactory(fx.Options), usuario));
        services.AddScoped<EstadoGrillas>();
        services.AddScoped<RetornoObra>();
        await using var proveedor = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(proveedor, proveedor.GetRequiredService<ILoggerFactory>());

        var parametros = id is null
            ? ParameterView.Empty
            : ParameterView.FromDictionary(new Dictionary<string, object?> { ["Id"] = id.Value });
        return await renderer.Dispatcher.InvokeAsync(async () =>
            WebUtility.HtmlDecode((await renderer.RenderComponentAsync<TPagina>(parametros)).ToHtmlString()));
    }

    private sealed class NavegacionFalsa : NavigationManager
    {
        public NavegacionFalsa() => Initialize("http://localhost/", "http://localhost/obras");
        protected override void NavigateToCore(string uri, NavigationOptions options) { }
    }

    private sealed class JsFalso : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => default;
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken token, object?[]? args) => default;
    }
}
