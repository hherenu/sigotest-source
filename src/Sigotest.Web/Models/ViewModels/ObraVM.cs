using SIGO.Services.Validaciones;

namespace SIGO.Models.ViewModels;

/// <summary>
/// Obra aplanada para la UI (grilla y formulario), sin entidad EF: la página no puede
/// editar por accidente algo trackeado ni acoplarse al esquema (mismo criterio que
/// CertificadoVM, auditoría 2026-07-20, M7).
/// </summary>
public class ObraVM
{
    public int Id { get; set; }

    public string Nombre { get; set; } = string.Empty;
    public string NumeroLicitacion { get; set; } = string.Empty;
    public string? Antecedentes { get; set; }
    public string? Contratista { get; set; }
    public string? PUByC { get; set; }
    public DateTime? FechaOferta { get; set; }
    public string? OfertaFinal { get; set; }
    public DateTime? FechaAdjudicacion { get; set; }
    public string? IFAdjudicacion { get; set; }
    public DateTime? FechaContrato { get; set; }
    public string? IFContrato { get; set; }
    public DateTime? FechaActaInicio { get; set; }
    public string? IFActaInicio { get; set; }
    public string? PlazoObra { get; set; }
    public DateTime? FechaFinalContrato { get; set; }
    public string? DirectorObra { get; set; }
    /// <summary>
    /// Presupuesto oficial por moneda: obligatorio en al menos una (hay obras solo en
    /// dólares). En el VM las tres son anulables para que el formulario las trate igual;
    /// en la entidad el de pesos no lo es (null ↔ 0, ver el mapeo en ObraService).
    /// </summary>
    public decimal? PresupuestoOficial { get; set; }
    public decimal? PresupuestoOficialUSD { get; set; }
    public decimal? PresupuestoOficialEUR { get; set; }
    /// <summary>Presupuesto adjudicado por moneda (opcional; cargado, manda sobre el oficial en Planificación).</summary>
    public decimal? PresupuestoAdjudicado { get; set; }
    public decimal? PresupuestoAdjudicadoUSD { get; set; }
    public decimal? PresupuestoAdjudicadoEUR { get; set; }

    /// <summary>Los seis importes con la regla de referencia (ver <see cref="PresupuestosObra"/>).</summary>
    public PresupuestosObra Presupuestos => new(
        PresupuestoOficial ?? 0m, PresupuestoOficialUSD, PresupuestoOficialEUR,
        PresupuestoAdjudicado, PresupuestoAdjudicadoUSD, PresupuestoAdjudicadoEUR);
    public int? DirectorUsuarioId { get; set; }
    /// <summary>Nombre del director para mostrar (usuario asignado, o el texto libre). Solo lectura del detalle.</summary>
    public string? DirectorNombre { get; set; }
    public string? IFDesignacion { get; set; }

    /// <summary>Token de concurrencia de la sesión: viaja al UPDATE/DELETE del servicio.</summary>
    public byte[] RowVersion { get; set; } = [];

    /// <summary>
    /// true si la obra tiene prórrogas registradas: la fecha de fin deja de editarse en
    /// el formulario (se modifica agregando o eliminando prórrogas). Lo cargan
    /// ObtenerAsync y ObtenerDetalleAsync.
    /// </summary>
    public bool TieneProrrogas { get; set; }

    /// <summary>Estado computado ("Proceso Licitatorio"/"Vigente"/"Plazo Vencido"/"Proyectada"); la regla vive en ObraValidator.</summary>
    public string Estado => ObraValidator.Estado(Antecedentes, FechaActaInicio, FechaFinalContrato, DateTime.Today);
}

/// <summary>Detalle de la obra (solo lectura) con los resúmenes de estructuras y tablas.</summary>
public class ObraDetalleVM : ObraVM
{
    /// <summary>Estructuras de costos ordenadas por fecha de creación.</summary>
    public List<EstructuraObraVM> EstructurasCostos { get; set; } = [];

    public List<TablaPonderacionObraVM> TablasPonderacion { get; set; } = [];

    /// <summary>Prórrogas de plazo ordenadas por número (la última es la única eliminable).</summary>
    public List<ProrrogaObraVM> Prorrogas { get; set; } = [];
}

/// <summary>Fila de prórroga en el detalle de la obra.</summary>
public record ProrrogaObraVM(int Id, int Numero, DateTime FechaFinAnterior, DateTime FechaFinNueva,
    DateTime? FechaActo, string? IFActo, string? Observaciones, byte[] RowVersion);

/// <summary>Alta de una prórroga (diálogo del detalle de la obra). La fecha anterior y el número los pone el servicio.</summary>
public class NuevaProrrogaVM
{
    public int ObraId { get; set; }
    public DateTime? FechaFinNueva { get; set; }
    public DateTime? FechaActo { get; set; }
    public string? IFActo { get; set; }
    public string? Observaciones { get; set; }
}

/// <summary>Modificación de una prórroga ya registrada (mismos campos que el alta).</summary>
public class EditarProrrogaVM : NuevaProrrogaVM
{
    public int Id { get; set; }

    /// <summary>Token de concurrencia de la fila que la página mostró.</summary>
    public byte[] RowVersion { get; set; } = [];
}

/// <summary>Resumen de una estructura de costos para el detalle de la obra.</summary>
public record EstructuraObraVM(int Id, string Nombre, DateTime FechaCreacion);

/// <summary>Tabla de ponderación con sus ítems (ya ordenados por número) para el detalle.</summary>
public class TablaPonderacionObraVM
{
    public int Id { get; set; }
    public string Nombre { get; set; } = string.Empty;
    public List<ItemPonderacionObraVM> Items { get; set; } = [];
}

/// <summary>Fila de la tabla de ponderación en el detalle de la obra.</summary>
public record ItemPonderacionObraVM(int Numero, string Insumo, decimal PesoPorcentaje, string? DescripcionINDEC);

/// <summary>Opción del dropdown "Director (usuario)": Id + Nombre, sin entidad Usuario.</summary>
public record DirectorCandidatoVM(int Id, string Nombre);
