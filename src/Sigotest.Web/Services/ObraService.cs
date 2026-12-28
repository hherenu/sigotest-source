using Microsoft.EntityFrameworkCore;
using SIGO.Data;
using SIGO.Models;
using SIGO.Models.Enums;
using SIGO.Models.ViewModels;
using SIGO.Services.Validaciones;

namespace SIGO.Services;

/// <summary>
/// ABM de obras detrás de las páginas Blazor del módulo: la UI trabaja con ObraVM y
/// este servicio concentra el acceso a datos, las reglas y la concurrencia.
/// </summary>
public class ObraService(IDbContextFactory<AppDbContext> dbFactory, ICurrentUser currentUser)
{
    /// <summary>Defensa en profundidad (ver <see cref="Roles.Exigir"/>): módulo Certificaciones.</summary>
    private void ExigirRol(string accion) => Roles.Exigir(currentUser.IsInRole, Roles.Certificaciones, accion);

    /// <summary>
    /// true salvo para los roles de Certificaciones: el usuario (un Director) solo ve las obras
    /// que tiene asignadas, y de ellas la ficha y las prórrogas (ver <see cref="Roles.Obras"/>).
    /// </summary>
    private bool SoloAsignadas => !Roles.TieneAlguno(currentUser.IsInRole, Roles.Certificaciones);

    /// <summary>Las obras que el usuario actual puede ver.</summary>
    private IQueryable<Obra> Visibles(IQueryable<Obra> obras)
    {
        if (!SoloAsignadas) return obras;
        var wu = currentUser.UserId;
        return obras.Where(o => o.DirectorUsuario != null && o.DirectorUsuario.WindowsUser == wu);
    }

    /// <summary>A un Director solo lo deja operar las prórrogas de las obras que tiene asignadas.</summary>
    private async Task ExigirObraVisibleAsync(AppDbContext db, int obraId)
    {
        if (!await Visibles(db.Obras).AnyAsync(o => o.Id == obraId))
            throw new InvalidOperationException("Esta obra no está asignada a tu usuario como director.");
    }

    /// <summary>
    /// Obras para la grilla, ordenadas por nombre. Proyección directa a VM (solo las
    /// columnas que la grilla muestra) + conteo de tablas de ponderación; el RowVersion
    /// viaja para que la eliminación use el token que la página vio. Un Director recibe solo
    /// las que tiene asignadas.
    /// </summary>
    public async Task<List<ObraVM>> ListarAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await Visibles(db.Obras.AsNoTracking())
            .OrderBy(o => o.Nombre)
            .Select(o => new ObraVM
            {
                Id = o.Id,
                Nombre = o.Nombre,
                NumeroLicitacion = o.NumeroLicitacion,
                Antecedentes = o.Antecedentes,
                Contratista = o.Contratista,
                FechaActaInicio = o.FechaActaInicio,
                FechaFinalContrato = o.FechaFinalContrato,
                RowVersion = o.RowVersion
            })
            .ToListAsync();
    }

    /// <summary>
    /// Obras con todos los datos de la ficha, para el Excel del listado. Con
    /// <paramref name="ids"/>, solo esas y en ese orden (el de la grilla, con su búsqueda,
    /// filtros y orden); sin ids, todas por nombre como la grilla.
    /// </summary>
    public async Task<List<ObraVM>> ListarParaExportarAsync(IReadOnlyList<int>? ids)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var query = db.Obras.AsNoTracking().Include(o => o.DirectorUsuario).AsQueryable();
        if (ids is not null) query = query.Where(o => ids.Contains(o.Id));
        var obras = (await query.OrderBy(o => o.Nombre).ToListAsync())
            .Select(o => Mapear(o, new ObraVM()))
            .ToList();
        if (ids is null) return obras;

        var posicion = new Dictionary<int, int>();
        for (var i = 0; i < ids.Count; i++) posicion.TryAdd(ids[i], i);
        return obras.OrderBy(o => posicion[o.Id]).ToList();
    }

    /// <summary>Obra completa para el formulario de edición. Null si no existe.</summary>
    public async Task<ObraVM?> ObtenerAsync(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var obra = await db.Obras.AsNoTracking().FirstOrDefaultAsync(o => o.Id == id);
        if (obra is null) return null;

        var vm = Mapear(obra, new ObraVM());
        vm.TieneProrrogas = await db.ProrrogasObra.AnyAsync(p => p.ObraId == id);
        return vm;
    }

    /// <summary>
    /// Obra con los resúmenes que muestra el detalle: estructuras (por fecha de
    /// creación) y tablas de ponderación con sus ítems (por número). Null si no existe.
    /// A un Director le devuelve solo la ficha y las prórrogas (estructuras y tablas van
    /// vacías, sin consultarlas), y null si la obra no es suya.
    /// </summary>
    public async Task<ObraDetalleVM?> ObtenerDetalleAsync(int id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        IQueryable<Obra> query = Visibles(db.Obras.AsNoTracking())
            .Include(o => o.Prorrogas)
            .Include(o => o.DirectorUsuario);
        if (!SoloAsignadas)
            query = query
                .Include(o => o.TablasPonderacion)
                    .ThenInclude(t => t.Items)
                .Include(o => o.EstructurasCostos);
        var obra = await query.FirstOrDefaultAsync(o => o.Id == id);
        if (obra is null) return null;

        var vm = Mapear(obra, new ObraDetalleVM());
        vm.Prorrogas = obra.Prorrogas
            .OrderBy(p => p.Numero)
            .Select(p => new ProrrogaObraVM(p.Id, p.Numero, p.FechaFinAnterior, p.FechaFinNueva,
                p.FechaActo, p.IFActo, p.Observaciones, p.RowVersion))
            .ToList();
        vm.TieneProrrogas = vm.Prorrogas.Count > 0;
        vm.EstructurasCostos = obra.EstructurasCostos
            .OrderBy(e => e.FechaCreacion)
            .Select(e => new EstructuraObraVM(e.Id, e.Nombre, e.FechaCreacion))
            .ToList();
        vm.TablasPonderacion = obra.TablasPonderacion
            .Select(t => new TablaPonderacionObraVM
            {
                Id = t.Id,
                Nombre = t.Nombre,
                Items = t.Items
                    .OrderBy(i => i.Numero)
                    .Select(i => new ItemPonderacionObraVM(i.Numero, i.Insumo, i.PesoPorcentaje, i.DescripcionINDEC))
                    .ToList()
            })
            .ToList();
        return vm;
    }

    /// <summary>
    /// Candidatos a director: usuarios activos con rol Director. Si la obra ya tiene
    /// asignado uno que perdió el rol o se desactivó, se conserva en la lista para
    /// no romper el valor guardado al editar otra cosa.
    /// </summary>
    public async Task<List<DirectorCandidatoVM>> CandidatosDirectorAsync(int? obraId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Usuarios.AsNoTracking()
            .Where(u => (u.Activo && u.Roles.Any(r => r.Rol == RolUsuario.Director))
                        || (obraId != null && db.Obras.Any(o => o.Id == obraId && o.DirectorUsuarioId == u.Id)))
            .OrderBy(u => u.Nombre)
            .Select(u => new DirectorCandidatoVM(u.Id, u.Nombre))
            .ToListAsync();
    }

    /// <summary>Alta de una obra con los datos del formulario.</summary>
    public async Task CrearAsync(ObraVM vm)
    {
        ExigirRol("crear la obra");
        Validacion.Exigir(ObraValidator.Guardar(vm.Nombre, vm.NumeroLicitacion, vm.Presupuestos));

        await using var db = await dbFactory.CreateDbContextAsync();
        await ExigirLicitacionUnicaAsync(db, vm);
        var obra = new Obra();
        Aplicar(vm, obra);
        db.Obras.Add(obra);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Rechaza el N° de licitación que ya tiene otra obra. Se compara en memoria (son pocas
    /// obras) para que la normalización sea solo la de <see cref="ObraValidator.ClaveLicitacion"/>.
    /// Sin índice único en la base: dos altas simultáneas del mismo número no se detectan.
    /// </summary>
    private static async Task ExigirLicitacionUnicaAsync(AppDbContext db, ObraVM vm)
    {
        if (ObraValidator.ClaveLicitacion(vm.NumeroLicitacion) is not string clave) return;

        var otras = await db.Obras.AsNoTracking()
            .Where(o => o.Id != vm.Id)
            .OrderBy(o => o.Id)
            .Select(o => new { o.Nombre, o.NumeroLicitacion })
            .ToListAsync();
        var existente = otras.FirstOrDefault(o => ObraValidator.ClaveLicitacion(o.NumeroLicitacion) == clave);
        Validacion.Exigir(ObraValidator.LicitacionDuplicada(vm.NumeroLicitacion.Trim(), existente?.Nombre.Trim()));
    }

    /// <summary>
    /// Actualiza una obra existente con el token de concurrencia de la sesión de
    /// edición: dos usuarios con el mismo formulario abierto no se pisan en silencio.
    /// </summary>
    public async Task ActualizarAsync(ObraVM vm)
    {
        ExigirRol("modificar la obra");
        Validacion.Exigir(ObraValidator.Guardar(vm.Nombre, vm.NumeroLicitacion, vm.Presupuestos));

        await using var db = await dbFactory.CreateDbContextAsync();
        var obra = await db.Obras.FirstOrDefaultAsync(o => o.Id == vm.Id)
            // La fila ya no existe: mismo desenlace que producía el UPDATE de la página
            // (0 filas afectadas) — Persistencia lo notifica como conflicto de concurrencia
            // ("recargá la página"), que es exactamente lo que corresponde hacer.
            ?? throw new DbUpdateConcurrencyException(
                "La obra fue eliminada por otro usuario mientras la editabas.");

        // Solo si cambia: una obra que ya estuviera repetida se tiene que poder editar.
        if (ObraValidator.ClaveLicitacion(vm.NumeroLicitacion) != ObraValidator.ClaveLicitacion(obra.NumeroLicitacion))
            await ExigirLicitacionUnicaAsync(db, vm);

        // Con prórrogas registradas la fecha de fin vigente la gobiernan ellas: el
        // formulario la muestra deshabilitada y acá se conserva la de la DB (espejo
        // server de esa regla, por si el VM llega de otro lado).
        var finVigente = obra.FechaFinalContrato;
        Aplicar(vm, obra);
        if (await db.ProrrogasObra.AnyAsync(p => p.ObraId == obra.Id))
            obra.FechaFinalContrato = finVigente;
        // Entidad completa como Modified (no solo las propiedades cambiadas): replica el
        // guardado anterior de la página — siempre emite el UPDATE, así el RowVersion de
        // la sesión se verifica aunque el usuario guarde sin cambios.
        db.Entry(obra).State = EntityState.Modified;
        db.Entry(obra).Property(o => o.RowVersion).OriginalValue = vm.RowVersion;
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Elimina una obra. El chequeo de dependencias (certificados, redeterminaciones,
    /// estructuras, tabla de ponderación, planificación) produce un mensaje específico
    /// antes de chocar con las FK Restrict; el RowVersion de la grilla viaja al DELETE.
    /// Devuelve false si ya la había eliminado otro usuario, para que la página informe.
    /// </summary>
    public async Task<bool> EliminarAsync(int obraId, byte[] rowVersion)
    {
        ExigirRol("eliminar la obra");
        await using var db = await dbFactory.CreateDbContextAsync();

        // Los 5 conteos en un solo round-trip (subconsultas correlacionadas); null si la
        // obra ya no existe.
        var deps = await db.Obras.AsNoTracking()
            .Where(o => o.Id == obraId)
            .Select(o => new
            {
                Certificados = db.Certificados.Count(c => c.ObraId == o.Id),
                Redeterminaciones = db.RedeterminacionesGuardadas.Count(r => r.ObraId == o.Id),
                Estructuras = o.EstructurasCostos.Count,
                Tablas = o.TablasPonderacion.Count,
                // Un plan sin bloques no guarda nada: hasta que BuildVmAsync dejó de crearlo,
                // con solo abrir la página la obra quedaba sin poder eliminarse. Las versiones
                // tomadas sí cuentan (son historia del plan aunque hoy no tenga bloques).
                Planes = db.Planificaciones.Count(p => p.ObraId == o.Id && p.Autorizantes.Any())
                    + db.PlanificacionSnapshots.Count(s => s.ObraId == o.Id)
            })
            .FirstOrDefaultAsync();
        if (deps is null) return false; // ya la borró otro usuario
        Validacion.Exigir(ObraValidator.Eliminar(deps.Certificados, deps.Redeterminaciones, deps.Estructuras, deps.Tablas, deps.Planes));

        var obra = await db.Obras.FirstOrDefaultAsync(o => o.Id == obraId);
        if (obra is null) return false; // ya la borró otro usuario

        // El plan vacío se va con la obra. Con el filtro en el DELETE: si alguien agregó un
        // bloque recién, el plan queda y la FK frena el borrado de la obra.
        await db.Planificaciones
            .Where(p => p.ObraId == obraId && !p.Autorizantes.Any())
            .ExecuteDeleteAsync();

        db.Entry(obra).Property(o => o.RowVersion).OriginalValue = rowVersion;
        db.Obras.Remove(obra);
        await db.SaveChangesAsync();
        return true;
    }

    // ── Prórrogas de plazo ───────────────────────────────────────────────────────

    /// <summary>
    /// Registra una prórroga: correlativo Max+1, parte del fin de contrato vigente y lo
    /// reemplaza por la fecha nueva. Prórroga y fecha de la obra se confirman en un único
    /// SaveChanges (el rowversion de la obra cambia: una edición concurrente de la ficha
    /// termina en conflicto, que es lo que corresponde). Un Director solo puede hacerlo en
    /// las obras que tiene asignadas.
    /// </summary>
    public async Task AgregarProrrogaAsync(NuevaProrrogaVM vm)
    {
        Roles.Exigir(currentUser.IsInRole, Roles.Obras, "registrar una prórroga");
        await using var db = await dbFactory.CreateDbContextAsync();

        var obra = await db.Obras.Include(o => o.Prorrogas)
            .FirstOrThrowAsync(o => o.Id == vm.ObraId, "Obra no encontrada.");
        await ExigirObraVisibleAsync(db, obra.Id);

        Validacion.Exigir(ObraValidator.AgregarProrroga(obra.FechaFinalContrato, vm.FechaFinNueva));

        obra.Prorrogas.Add(new ProrrogaObra
        {
            Numero = (obra.Prorrogas.Count == 0 ? 0 : obra.Prorrogas.Max(p => p.Numero)) + 1,
            FechaFinAnterior = obra.FechaFinalContrato!.Value,
            FechaFinNueva = vm.FechaFinNueva!.Value.Date,
            FechaActo = vm.FechaActo?.Date,
            IFActo = Recortar(vm.IFActo),
            Observaciones = Recortar(vm.Observaciones)
        });
        obra.FechaFinalContrato = vm.FechaFinNueva.Value.Date;
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Modifica una prórroga con el token de la fila que vio la página. Si cambia la fecha
    /// (solo en la última) se actualiza también el fin vigente de la obra en el mismo
    /// SaveChanges: si mientras tanto alguien agregó otra, el rowversion de la obra lo
    /// detecta y termina en conflicto.
    /// </summary>
    public async Task ModificarProrrogaAsync(EditarProrrogaVM vm)
    {
        Roles.Exigir(currentUser.IsInRole, Roles.Obras, "modificar una prórroga");
        await using var db = await dbFactory.CreateDbContextAsync();
        var prorroga = await db.ProrrogasObra.Include(p => p.Obra)
            .FirstOrThrowAsync(p => p.Id == vm.Id, "La prórroga ya no existe: otro usuario la eliminó. Recargá la página.");
        await ExigirObraVisibleAsync(db, prorroga.ObraId);

        var hayPosterior = await HayPosteriorAsync(db, prorroga);
        Validacion.Exigir(ObraValidator.ModificarProrroga(prorroga.Numero, prorroga.FechaFinAnterior,
            prorroga.FechaFinNueva, vm.FechaFinNueva, hayPosterior));

        var fechaNueva = vm.FechaFinNueva!.Value.Date;
        if (fechaNueva != prorroga.FechaFinNueva.Date)
        {
            prorroga.FechaFinNueva = fechaNueva;
            prorroga.Obra.FechaFinalContrato = fechaNueva;
        }
        prorroga.FechaActo = vm.FechaActo?.Date;
        prorroga.IFActo = Recortar(vm.IFActo);
        prorroga.Observaciones = Recortar(vm.Observaciones);
        db.AplicarTokenSesion(prorroga, vm.RowVersion, p => p.Observaciones);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Elimina la última prórroga de la obra y restaura la fecha de fin anterior. false
    /// si ya no existía (patrón "ya eliminado por otro usuario"). El token de la fila que vio
    /// la página viaja al DELETE: si otro usuario la modificó, termina en conflicto. Un
    /// Director, solo en las obras que tiene asignadas.
    /// </summary>
    public async Task<bool> EliminarProrrogaAsync(int prorrogaId, byte[] rowVersion)
    {
        Roles.Exigir(currentUser.IsInRole, Roles.Obras, "eliminar una prórroga");
        await using var db = await dbFactory.CreateDbContextAsync();

        var prorroga = await db.ProrrogasObra.Include(p => p.Obra)
            .FirstOrDefaultAsync(p => p.Id == prorrogaId);
        if (prorroga is null) return false;
        await ExigirObraVisibleAsync(db, prorroga.ObraId);

        var hayPosterior = await HayPosteriorAsync(db, prorroga);
        Validacion.Exigir(ObraValidator.EliminarProrroga(prorroga.Numero, hayPosterior));

        prorroga.Obra.FechaFinalContrato = prorroga.FechaFinAnterior;
        db.Entry(prorroga).Property(p => p.RowVersion).OriginalValue = rowVersion;
        db.ProrrogasObra.Remove(prorroga);
        await db.SaveChangesAsync();
        return true;
    }

    // ── Cambio de plazo con planificación cargada ────────────────────────────────

    /// <summary>
    /// Aviso para confirmar un nuevo fin de contrato (modificar o eliminar una prórroga) que
    /// deja afuera meses con montos planificados. Null si no deja ninguno.
    /// </summary>
    public async Task<string?> AvisoNuevoFinAsync(int obraId, DateTime? finNuevo)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var obra = await Visibles(db.Obras.AsNoTracking()).FirstOrDefaultAsync(o => o.Id == obraId);
        return obra is null
            ? null
            : await AvisoCambioDePlazoAsync(db, obra, obra.FechaActaInicio ?? obra.FechaContrato, finNuevo);
    }

    /// <summary>
    /// Como <see cref="AvisoNuevoFinAsync"/>, para la ficha: ahí también puede cambiar el
    /// inicio. Con prórrogas el fin no se toma del VM, igual que en <see cref="ActualizarAsync"/>.
    /// </summary>
    public async Task<string?> AvisoCambioDePlazoAsync(ObraVM vm)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var obra = await Visibles(db.Obras.AsNoTracking()).FirstOrDefaultAsync(o => o.Id == vm.Id);
        if (obra is null) return null;
        var fin = await db.ProrrogasObra.AnyAsync(p => p.ObraId == vm.Id) ? obra.FechaFinalContrato : vm.FechaFinalContrato;
        return await AvisoCambioDePlazoAsync(db, obra, vm.FechaActaInicio ?? vm.FechaContrato, fin);
    }

    /// <summary>Solo los meses que saca ESTE cambio: los que ya estaban fuera de plazo no se repiten.</summary>
    private static async Task<string?> AvisoCambioDePlazoAsync(AppDbContext db, Obra obra, DateTime? inicioNuevo, DateTime? finNuevo)
    {
        var inicio = obra.FechaActaInicio ?? obra.FechaContrato;
        var montos = await db.PlanMontos.AsNoTracking()
            .Where(m => m.Autorizante.Planificacion.ObraId == obra.Id && m.Concepto == ConceptoPlanMonto.Mensual
                && m.Monto != 0 && m.Anio != null && m.Mes != null)
            .Select(m => new { Anio = m.Anio!.Value, Mes = m.Mes!.Value, m.Moneda, m.Monto })
            .ToListAsync();
        return PlanificacionValidator.AvisoCambioDePlazo(montos
            .Where(m => PlanificacionValidator.FueraDePlazo(m.Anio, m.Mes, inicioNuevo, finNuevo)
                && !PlanificacionValidator.FueraDePlazo(m.Anio, m.Mes, inicio, obra.FechaFinalContrato))
            .Select(m => (m.Anio, m.Mes, m.Moneda, m.Monto)));
    }

    // ── helpers ──────────────────────────────────────────────────────────────────

    /// <summary>true si la obra tiene prórrogas posteriores a esta (parten de su fecha).</summary>
    private static Task<bool> HayPosteriorAsync(AppDbContext db, ProrrogaObra prorroga) =>
        db.ProrrogasObra.AnyAsync(p => p.ObraId == prorroga.ObraId && p.Numero > prorroga.Numero);

    /// <summary>Texto opcional: sin espacios en los extremos, y vacío = null.</summary>
    private static string? Recortar(string? texto) => string.IsNullOrWhiteSpace(texto) ? null : texto.Trim();

    /// <summary>Entidad → VM (todos los campos del formulario/detalle + Id y RowVersion).</summary>
    private static T Mapear<T>(Obra o, T vm) where T : ObraVM
    {
        vm.Id = o.Id;
        vm.Nombre = o.Nombre;
        vm.NumeroLicitacion = o.NumeroLicitacion;
        vm.Antecedentes = o.Antecedentes;
        vm.Contratista = o.Contratista;
        vm.PUByC = o.PUByC;
        vm.FechaOferta = o.FechaOferta;
        vm.OfertaFinal = o.OfertaFinal;
        vm.FechaAdjudicacion = o.FechaAdjudicacion;
        vm.IFAdjudicacion = o.IFAdjudicacion;
        vm.FechaContrato = o.FechaContrato;
        vm.IFContrato = o.IFContrato;
        vm.FechaActaInicio = o.FechaActaInicio;
        vm.IFActaInicio = o.IFActaInicio;
        vm.PlazoObra = o.PlazoObra;
        vm.FechaFinalContrato = o.FechaFinalContrato; // vigente (ver Obra.FechaFinalContrato)
        vm.DirectorObra = o.DirectorObra;
        vm.PresupuestoOficial = o.PresupuestoOficial > 0 ? o.PresupuestoOficial : null; // 0 en la entidad = vacío
        vm.PresupuestoOficialUSD = o.PresupuestoOficialUSD;
        vm.PresupuestoOficialEUR = o.PresupuestoOficialEUR;
        vm.PresupuestoAdjudicado = o.PresupuestoAdjudicado;
        vm.PresupuestoAdjudicadoUSD = o.PresupuestoAdjudicadoUSD;
        vm.PresupuestoAdjudicadoEUR = o.PresupuestoAdjudicadoEUR;
        vm.DirectorUsuarioId = o.DirectorUsuarioId;
        vm.DirectorNombre = o.DirectorNombre;
        vm.IFDesignacion = o.IFDesignacion;
        vm.RowVersion = o.RowVersion;
        return vm;
    }

    /// <summary>
    /// VM → entidad: solo los campos que el formulario edita. CorreoDirectorObra y los
    /// campos de auditoría no se tocan (en edición conservan el valor cargado de la DB).
    /// </summary>
    private static void Aplicar(ObraVM vm, Obra o)
    {
        o.Nombre = vm.Nombre;
        o.NumeroLicitacion = vm.NumeroLicitacion.Trim();
        o.Antecedentes = vm.Antecedentes;
        o.Contratista = vm.Contratista;
        o.PUByC = vm.PUByC;
        o.FechaOferta = vm.FechaOferta;
        o.OfertaFinal = vm.OfertaFinal;
        o.FechaAdjudicacion = vm.FechaAdjudicacion;
        o.IFAdjudicacion = vm.IFAdjudicacion;
        o.FechaContrato = vm.FechaContrato;
        o.IFContrato = vm.IFContrato;
        o.FechaActaInicio = vm.FechaActaInicio;
        o.IFActaInicio = vm.IFActaInicio;
        o.PlazoObra = vm.PlazoObra;
        o.FechaFinalContrato = vm.FechaFinalContrato;
        o.DirectorObra = vm.DirectorObra;
        o.PresupuestoOficial = vm.PresupuestoOficial ?? 0m; // la columna no es anulable: vacío = 0
        o.PresupuestoOficialUSD = vm.PresupuestoOficialUSD;
        o.PresupuestoOficialEUR = vm.PresupuestoOficialEUR;
        o.PresupuestoAdjudicado = vm.PresupuestoAdjudicado;
        o.PresupuestoAdjudicadoUSD = vm.PresupuestoAdjudicadoUSD;
        o.PresupuestoAdjudicadoEUR = vm.PresupuestoAdjudicadoEUR;
        o.DirectorUsuarioId = vm.DirectorUsuarioId;
        o.IFDesignacion = vm.IFDesignacion;
    }
}
