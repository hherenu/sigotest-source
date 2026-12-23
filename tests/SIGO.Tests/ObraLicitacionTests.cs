using Microsoft.EntityFrameworkCore;
using SIGO.Models;
using SIGO.Models.ViewModels;
using SIGO.Services;

namespace SIGO.Tests;

/// <summary>
/// N° de licitación único entre obras, en el alta y en la edición. Los que todavía no
/// tienen número («A definir», «-») se pueden repetir.
/// </summary>
public class ObraLicitacionTests(LocalDbFixture fx) : IClassFixture<LocalDbFixture>
{
    private ObraService Svc() => new(new TestDbFactory(fx.Options), new FakeCurrentUser(Roles.Admin));

    private static ObraVM Nueva(string licitacion, string nombre = "Obra") =>
        new() { Nombre = nombre, NumeroLicitacion = licitacion, PresupuestoOficial = 1000m };

    /// <summary>Inserta directo en la base, sin pasar por el control del servicio.</summary>
    private async Task<int> SembrarAsync(string licitacion, string nombre = "Obra")
    {
        await using var db = fx.CrearContexto();
        var obra = new Obra { Nombre = nombre, NumeroLicitacion = licitacion, PresupuestoOficial = 1000m };
        db.Obras.Add(obra);
        await db.SaveChangesAsync();
        return obra.Id;
    }

    private async Task<List<string>> LicitacionesAsync(string prefijo)
    {
        await using var db = fx.CrearContexto();
        return await db.Obras.Where(o => o.NumeroLicitacion.StartsWith(prefijo))
            .OrderBy(o => o.Id).Select(o => o.NumeroLicitacion).ToListAsync();
    }

    [Theory]
    [InlineData("LP101/25 G1")]
    [InlineData("LP 101/25 G1")]
    [InlineData(" lp101/25 g1 ")]
    public async Task Crear_LicitacionExistente_RechazaYNombraLaObra(string repetida)
    {
        if ((await LicitacionesAsync("LP101/25")).Count == 0)
            await SembrarAsync("LP101/25 G1", "Escaleras");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Svc().CrearAsync(Nueva(repetida)));

        Assert.Equal($"Ya existe una obra con la licitación «{repetida.Trim()}»: Escaleras.", ex.Message);
    }

    [Fact]
    public async Task Crear_OtroGrupo_PasaYGuardaSinEspaciosEnLosExtremos()
    {
        await SembrarAsync("LP 102/25 G1");

        await Svc().CrearAsync(Nueva(" LP 102/25 G2 "));

        Assert.Equal(["LP 102/25 G1", "LP 102/25 G2"], await LicitacionesAsync("LP 102/25"));
    }

    [Fact]
    public async Task Crear_SinNumeroDefinido_SePuedeRepetir()
    {
        await Svc().CrearAsync(Nueva("A definir"));
        await Svc().CrearAsync(Nueva("A definir"));

        Assert.Equal(2, (await LicitacionesAsync("A definir")).Count);
    }

    [Fact]
    public async Task Actualizar_ALicitacionDeOtraObra_RechazaYNoGuarda()
    {
        await SembrarAsync("LP 103/25", "Plaza");
        var id = await SembrarAsync("Pendiente");
        var vm = (await Svc().ObtenerAsync(id))!;
        vm.NumeroLicitacion = "LP103/25";

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Svc().ActualizarAsync(vm));

        Assert.Contains("Plaza", ex.Message);
        Assert.Equal("Pendiente", (await Svc().ObtenerAsync(id))!.NumeroLicitacion);
    }

    [Fact]
    public async Task Actualizar_ObraYaRepetida_SinCambiarLaLicitacion_Pasa()
    {
        await SembrarAsync("LP 104/25");
        var id = await SembrarAsync("LP 104/25");
        var vm = (await Svc().ObtenerAsync(id))!;
        vm.Contratista = "Contratista SA";

        await Svc().ActualizarAsync(vm);

        Assert.Equal("Contratista SA", (await Svc().ObtenerAsync(id))!.Contratista);
    }
}
