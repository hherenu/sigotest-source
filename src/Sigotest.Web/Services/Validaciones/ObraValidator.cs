using System.Linq.Expressions;
using SIGO.Models;

namespace SIGO.Services.Validaciones;

/// <summary>
/// Reglas puras de la obra, sin acceso a datos: el servicio les pasa lo que ya leyó
/// y lanza si devuelven error; la UI puede evaluarlas con el mismo criterio.
/// </summary>
public static class ObraValidator
{
    /// <summary>
    /// Estado computado de la obra, en orden de precedencia:
    /// "Proceso Licitatorio" si tiene antecedentes (expediente) y el acta de inicio es
    /// posterior a hoy (todavía no arrancó); si no, según el plazo contractual:
    /// "Vigente" mientras la fecha final no pasó y "Plazo Vencido" después; sin fecha
    /// final, "Proyectada".
    /// ÚNICA implementación (ObraVM y ObraOpcionVM delegan acá); `hoy` viene por
    /// parámetro para que la regla sea testeable sin depender del reloj.
    /// </summary>
    public static string Estado(string? antecedentes, DateTime? fechaActaInicio,
        DateTime? fechaFinalContrato, DateTime hoy)
    {
        if (!string.IsNullOrWhiteSpace(antecedentes)
            && fechaActaInicio.HasValue && fechaActaInicio.Value.Date > hoy.Date)
            return "Proceso Licitatorio";

        if (fechaFinalContrato.HasValue)
            return fechaFinalContrato.Value.Date >= hoy.Date ? "Vigente" : "Plazo Vencido";

        return "Proyectada";
    }

    /// <summary>
    /// Predicado traducible a SQL: obras cuyo estado NO es "Proyectada" (las únicas que
    /// participan del módulo de Planificación). Es el espejo de <see cref="Estado"/>
    /// sobre la entidad —ObraValidatorTests verifica que ambos coincidan—; si cambia
    /// la regla del estado, cambia acá también.
    /// </summary>
    public static Expression<Func<Obra, bool>> EnPlanificacion(DateTime hoy)
    {
        var hoyFecha = hoy.Date;
        return o => o.FechaFinalContrato != null
            || (!string.IsNullOrWhiteSpace(o.Antecedentes)
                && o.FechaActaInicio != null && o.FechaActaInicio.Value.Date > hoyFecha);
    }

    /// <summary>
    /// Campos mínimos del alta/edición. Defensa en profundidad detrás de los
    /// RequiredValidator del formulario (mismos mensajes): un servicio invocado desde
    /// otro lado no puede guardar una obra sin identificar ni sin presupuesto oficial.
    /// El oficial es obligatorio en AL MENOS una moneda (hay obras solo en dólares):
    /// ninguna moneda en particular es obligatoria.
    /// </summary>
    public static string? Guardar(string? nombre, string? numeroLicitacion, PresupuestosObra presupuestos)
    {
        if (string.IsNullOrWhiteSpace(nombre))
            return "El nombre es obligatorio";
        if (string.IsNullOrWhiteSpace(numeroLicitacion))
            return "La licitación es obligatoria";
        // En pesos el oficial no es anulable en la entidad: 0 = vacío, negativo = inválido.
        decimal?[] cargados =
        [
            presupuestos.OficialPesos == 0 ? null : presupuestos.OficialPesos,
            presupuestos.OficialUSD, presupuestos.OficialEUR,
            presupuestos.AdjudicadoPesos, presupuestos.AdjudicadoUSD, presupuestos.AdjudicadoEUR
        ];
        if (cargados.Any(p => Presupuesto(p) is not null))
            return PresupuestoNoPositivo;
        if (!presupuestos.TieneOficial)
            return "El presupuesto oficial es obligatorio en al menos una moneda";
        return null;
    }

    /// <summary>
    /// Clave para comparar N° de licitación: sin espacios y en mayúsculas («LP253/25 G1» y
    /// «lp 253/25 g1» son la misma). El renglón o grupo (R1, G2) es parte del número: cada
    /// uno es una obra. null si no tiene ningún dígito («A definir», «-»): todavía no
    /// identifica una licitación y puede repetirse.
    /// </summary>
    public static string? ClaveLicitacion(string? numeroLicitacion) =>
        numeroLicitacion is not null && numeroLicitacion.Any(char.IsDigit)
            ? string.Concat(numeroLicitacion.Where(c => !char.IsWhiteSpace(c))).ToUpperInvariant()
            : null;

    /// <summary>N° de licitación único; <paramref name="obraExistente"/> es la obra que ya lo tiene (null = ninguna).</summary>
    public static string? LicitacionDuplicada(string numeroLicitacion, string? obraExistente) =>
        obraExistente is null ? null : $"Ya existe una obra con la licitación «{numeroLicitacion}»: {obraExistente}.";

    public const string PresupuestoNoPositivo = "Los presupuestos deben ser mayores a cero (o quedar vacíos)";

    /// <summary>
    /// Cada importe del presupuesto, en cualquier moneda: vacío o mayor a cero. Guardar la
    /// exige en los seis y el form de la obra la evalúa tal cual con un RadzenCustomValidator
    /// por campo (docs/convenciones-ui.md).
    /// </summary>
    public static string? Presupuesto(decimal? importe) => importe is <= 0 ? PresupuestoNoPositivo : null;

    /// <summary>
    /// Alta de una prórroga: la obra tiene que tener fin de contrato vigente (es lo que
    /// se extiende) y la fecha nueva tiene que ser posterior. Se compara por fecha
    /// calendario, igual que <see cref="Estado"/>.
    /// </summary>
    public static string? AgregarProrroga(DateTime? fechaFinVigente, DateTime? fechaFinNueva)
    {
        if (fechaFinVigente is null)
            return "La obra no tiene fecha de fin de contrato: cargala en la ficha antes de registrar una prórroga.";
        if (fechaFinNueva is null)
            return "La nueva fecha de fin es obligatoria.";
        if (fechaFinNueva.Value.Date <= fechaFinVigente.Value.Date)
            return $"La nueva fecha de fin ({fechaFinNueva:dd/MM/yyyy}) debe ser posterior a la vigente ({fechaFinVigente:dd/MM/yyyy}).";
        return null;
    }

    /// <summary>
    /// Modificación de una prórroga: la fecha de fin solo cambia en la última (las
    /// posteriores parten de ella, ver <see cref="EliminarProrroga"/>) y sigue siendo
    /// posterior a la que extiende. El acto, el IF y las observaciones se corrigen en
    /// cualquiera.
    /// </summary>
    public static string? ModificarProrroga(int numero, DateTime fechaFinAnterior, DateTime fechaFinActual,
        DateTime? fechaFinNueva, bool hayPosterior)
    {
        if (fechaFinNueva is null)
            return "La nueva fecha de fin es obligatoria.";
        if (fechaFinNueva.Value.Date == fechaFinActual.Date)
            return null;
        if (hayPosterior)
            return $"Solo se puede cambiar la fecha de la última prórroga de la obra. La prórroga N°{numero} tiene posteriores que parten de su fecha.";
        if (fechaFinNueva.Value.Date <= fechaFinAnterior.Date)
            return $"La nueva fecha de fin ({fechaFinNueva:dd/MM/yyyy}) debe ser posterior a la que extiende ({fechaFinAnterior:dd/MM/yyyy}).";
        return null;
    }

    /// <summary>
    /// Solo la última prórroga de la obra puede eliminarse (restaura su fecha anterior):
    /// las posteriores parten de su fecha nueva y quitar una intermedia dejaría el
    /// encadenado y la numeración inconsistentes. Misma regla que los disparos de
    /// redeterminación.
    /// </summary>
    public static string? EliminarProrroga(int numero, bool hayPosterior) =>
        hayPosterior
            ? $"Solo se puede eliminar la última prórroga de la obra. La prórroga N°{numero} tiene posteriores que parten de su fecha."
            : null;

    /// <summary>
    /// Mensaje específico antes de chocar con las FK Restrict al eliminar: qué
    /// historial tiene la obra y por qué no puede eliminarse. Null si no tiene
    /// dependencias y puede borrarse.
    /// </summary>
    public static string? Eliminar(int certificados, int redeterminaciones, int estructuras,
        int tablasPonderacion, int planificaciones)
    {
        var partes = new List<string>();
        if (certificados > 0) partes.Add($"{certificados} certificado(s)");
        if (redeterminaciones > 0) partes.Add($"{redeterminaciones} redeterminación(es)");
        if (estructuras > 0) partes.Add($"{estructuras} estructura(s) de costos");
        if (tablasPonderacion > 0) partes.Add("tabla de ponderación");
        if (planificaciones > 0) partes.Add("planificación");

        return partes.Count > 0
            ? $"La obra tiene {string.Join(", ", partes)} asociados. "
              + "Eliminá primero ese historial si realmente corresponde borrarla."
            : null;
    }
}
