using Microsoft.EntityFrameworkCore;
using SIGO.Models;
using SIGO.Models.ViewModels;
using SIGO.Services;

namespace SIGO.Tests;

/// <summary>
/// Prórrogas de plazo de la obra contra LocalDB real: correlativo, encadenado de fechas,
/// fin de contrato vigente en la obra, eliminación solo de la última y la ficha que no
/// pisa la fecha vigente cuando hay prórrogas.
/// </summary>
public class ObraProrrogaTests(LocalDbFixture fx) : IClassFixture<LocalDbFixture>
{
    private ObraService Svc() => new(new TestDbFactory(fx.Options), new FakeCurrentUser(Roles.Admin));

    private async Task<int> CrearObraAsync(DateTime? fechaFin)
    {
        await using var db = fx.CrearContexto();
        var obra = new Obra
        {
            Nombre = $"Obra prórroga {Guid.NewGuid():N}", NumeroLicitacion = "LP PRO",
            PresupuestoOficial = 1000m, FechaFinalContrato = fechaFin
        };
        db.Obras.Add(obra);
        await db.SaveChangesAsync();
        return obra.Id;
    }

    private async Task<Obra> ObraAsync(int id)
    {
        await using var db = fx.CrearContexto();
        return await db.Obras.AsNoTracking().Include(o => o.Prorrogas).SingleAsync(o => o.Id == id);
    }

    [Fact]
    public async Task Agregar_EncadenaFechasYActualizaElFinVigente()
    {
        var obraId = await CrearObraAsync(new DateTime(2030, 6, 30));
        var svc = Svc();

        await svc.AgregarProrrogaAsync(new NuevaProrrogaVM
        {
            ObraId = obraId, FechaFinNueva = new DateTime(2030, 9, 30, 15, 0, 0), IFActo = "  IF-2030-1  "
        });
        await svc.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2031, 1, 31) });

        var obra = await ObraAsync(obraId);
        Assert.Equal(new DateTime(2031, 1, 31), obra.FechaFinalContrato); // vigente = última
        var prorrogas = obra.Prorrogas.OrderBy(p => p.Numero).ToList();
        Assert.Equal([1, 2], prorrogas.Select(p => p.Numero));
        Assert.Equal(new DateTime(2030, 6, 30), prorrogas[0].FechaFinAnterior);
        Assert.Equal(new DateTime(2030, 9, 30), prorrogas[0].FechaFinNueva); // normalizada al día
        Assert.Equal("IF-2030-1", prorrogas[0].IFActo);                     // recortado
        Assert.Equal(new DateTime(2030, 9, 30), prorrogas[1].FechaFinAnterior);
        Assert.Equal(new DateTime(2031, 1, 31), prorrogas[1].FechaFinNueva);

        // El detalle y el form ven las prórrogas.
        var detalle = await svc.ObtenerDetalleAsync(obraId);
        Assert.Equal(2, detalle!.Prorrogas.Count);
        Assert.True(detalle.TieneProrrogas);
        Assert.True((await svc.ObtenerAsync(obraId))!.TieneProrrogas);
    }

    [Fact]
    public async Task Agregar_SinFinVigenteOFechaNoPosterior_Rechaza()
    {
        var svc = Svc();

        var sinFin = await CrearObraAsync(null);
        var ex1 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = sinFin, FechaFinNueva = new DateTime(2030, 1, 1) }));
        Assert.Contains("no tiene fecha de fin", ex1.Message);

        var obraId = await CrearObraAsync(new DateTime(2030, 6, 30));
        var ex2 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2030, 6, 30) }));
        Assert.Contains("debe ser posterior", ex2.Message);
        var ex3 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            svc.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = null }));
        Assert.Contains("obligatoria", ex3.Message);

        Assert.Equal(new DateTime(2030, 6, 30), (await ObraAsync(obraId)).FechaFinalContrato); // intacta
    }

    [Fact]
    public async Task Eliminar_SoloLaUltimaYRestauraLaFechaAnterior()
    {
        var obraId = await CrearObraAsync(new DateTime(2030, 6, 30));
        var svc = Svc();
        await svc.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2030, 9, 30) });
        await svc.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2031, 1, 31) });
        var prorrogas = (await ObraAsync(obraId)).Prorrogas.OrderBy(p => p.Numero).ToList();

        // La primera tiene posteriores: rechazo sin tocar nada.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.EliminarProrrogaAsync(prorrogas[0].Id, prorrogas[0].RowVersion));
        Assert.Contains("Solo se puede eliminar la última", ex.Message);
        Assert.Equal(new DateTime(2031, 1, 31), (await ObraAsync(obraId)).FechaFinalContrato);

        // La última: se elimina y la obra vuelve a la fecha anterior a ella.
        Assert.True(await svc.EliminarProrrogaAsync(prorrogas[1].Id, prorrogas[1].RowVersion));
        var obra = await ObraAsync(obraId);
        Assert.Equal(new DateTime(2030, 9, 30), obra.FechaFinalContrato);
        Assert.Single(obra.Prorrogas);

        // Ya eliminada: false (patrón "ya la borró otro usuario").
        Assert.False(await svc.EliminarProrrogaAsync(prorrogas[1].Id, prorrogas[1].RowVersion));

        // Sin prórrogas queda el fin original.
        Assert.True(await svc.EliminarProrrogaAsync(prorrogas[0].Id, prorrogas[0].RowVersion));
        Assert.Equal(new DateTime(2030, 6, 30), (await ObraAsync(obraId)).FechaFinalContrato);
    }

    private static EditarProrrogaVM Editar(ProrrogaObraVM p) => new()
    {
        Id = p.Id, FechaFinNueva = p.FechaFinNueva, FechaActo = p.FechaActo, IFActo = p.IFActo,
        Observaciones = p.Observaciones, RowVersion = p.RowVersion
    };

    [Fact]
    public async Task Modificar_LaUltimaActualizaElFinVigenteYLasOtrasSoloSusDatos()
    {
        var obraId = await CrearObraAsync(new DateTime(2030, 6, 30));
        var svc = Svc();
        await svc.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2030, 9, 30) });
        await svc.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2031, 1, 31) });
        var filas = (await svc.ObtenerDetalleAsync(obraId))!.Prorrogas;

        // Intermedia: los datos del acto sí, la fecha no (la segunda parte de ella).
        var primera = Editar(filas[0]);
        primera.IFActo = "  IF-CORREGIDO  ";
        await svc.ModificarProrrogaAsync(primera);
        primera = Editar((await svc.ObtenerDetalleAsync(obraId))!.Prorrogas[0]);
        Assert.Equal("IF-CORREGIDO", primera.IFActo);
        primera.FechaFinNueva = new DateTime(2030, 10, 31);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ModificarProrrogaAsync(primera));
        Assert.Contains("última prórroga", ex.Message);
        Assert.Equal(new DateTime(2031, 1, 31), (await ObraAsync(obraId)).FechaFinalContrato);

        // Última: la fecha nueva pasa a ser el fin vigente de la obra.
        var segunda = Editar(filas[1]);
        segunda.FechaFinNueva = new DateTime(2030, 12, 15);
        await svc.ModificarProrrogaAsync(segunda);
        var obra = await ObraAsync(obraId);
        Assert.Equal(new DateTime(2030, 12, 15), obra.FechaFinalContrato);
        var ultima = obra.Prorrogas.Single(p => p.Numero == 2);
        Assert.Equal(new DateTime(2030, 12, 15), ultima.FechaFinNueva);
        Assert.Equal(new DateTime(2030, 9, 30), ultima.FechaFinAnterior);
    }

    [Fact]
    public async Task ModificarOEliminar_ConUnaFilaViejaOEliminada_NoPisaNada()
    {
        var obraId = await CrearObraAsync(new DateTime(2030, 6, 30));
        var svc = Svc();
        await svc.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2030, 9, 30) });
        var fila = (await svc.ObtenerDetalleAsync(obraId))!.Prorrogas.Single();

        var uno = Editar(fila);
        uno.Observaciones = "La que quedó";
        await svc.ModificarProrrogaAsync(uno);
        var otro = Editar(fila); // misma pantalla, abierta antes del cambio de arriba
        otro.Observaciones = "Pisada";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => svc.ModificarProrrogaAsync(otro));
        Assert.Equal("La que quedó", (await ObraAsync(obraId)).Prorrogas.Single().Observaciones);

        // Eliminar desde esa misma pantalla tampoco: borraría una corrección que no se vio.
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => svc.EliminarProrrogaAsync(fila.Id, fila.RowVersion));
        Assert.Equal(new DateTime(2030, 9, 30), (await ObraAsync(obraId)).FechaFinalContrato);

        fila = (await svc.ObtenerDetalleAsync(obraId))!.Prorrogas.Single();
        Assert.True(await svc.EliminarProrrogaAsync(fila.Id, fila.RowVersion));
        var ex = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => svc.ModificarProrrogaAsync(otro));
        Assert.Contains("ya no existe", ex.Message);
    }

    [Fact]
    public async Task ActualizarFicha_ConProrrogas_ConservaElFinVigente()
    {
        var obraId = await CrearObraAsync(new DateTime(2030, 6, 30));
        var svc = Svc();
        await svc.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2030, 9, 30) });

        // Un VM que llega con otra fecha de fin (el form la deshabilita, pero el servicio
        // es el espejo): se guarda el resto y la fecha vigente se conserva.
        var vm = (await svc.ObtenerAsync(obraId))!;
        vm.Contratista = "Contratista SA";
        vm.FechaFinalContrato = new DateTime(2029, 1, 1);
        await svc.ActualizarAsync(vm);

        var obra = await ObraAsync(obraId);
        Assert.Equal("Contratista SA", obra.Contratista);
        Assert.Equal(new DateTime(2030, 9, 30), obra.FechaFinalContrato);
    }
}
