using SIGO.Services.Validaciones;

namespace SIGO.Models.ViewModels;

/// <summary>Fila calculada para la vista de detalle/carga de un certificado.</summary>
public class ItemCertificadoVM
{
    public int ItemEstructuraId { get; set; }
    public string? Codigo { get; set; }
    public string Descripcion { get; set; } = string.Empty;
    public string? Unidad { get; set; }
    public bool EsAgrupador { get; set; }
    public int? AgrupadorPadreId { get; set; }
    public int Orden { get; set; }

    // Contrato
    public decimal? CantidadContrato { get; set; }
    public decimal? PUBasico { get; set; }
    public decimal? MontoContrato { get; set; }

    // Anterior (acumulado de certificados previos cerrados)
    public decimal CantidadAnterior { get; set; }
    public decimal MontoAnterior { get; set; }

    // Mes actual (editable en la vista Cargar; puede ser negativo)
    public decimal CantidadMes { get; set; }
    public decimal MontoMes { get; set; }

    // Acumulado
    public decimal CantidadAcumulada => CantidadAnterior + CantidadMes;
    public decimal MontoAcumulado => MontoAnterior + MontoMes;

    // Porcentajes sobre cantidad contratada (null si es agrupador o sin cantidad).
    // Los asigna el servicio: en borrador el % Mes es el valor guardado tal cual se
    // tipeó (4 decimales, round-trip sin pérdida); cerrado usa el snapshot congelado.
    // El formateo a 2 decimales es responsabilidad de la vista.
    public decimal? PorcentajeAnterior { get; set; }
    public decimal? PorcentajeMes { get; set; }
    public decimal? PorcentajeAcumulado { get; set; }
}

/// <summary>
/// % de avance sobre el monto de contrato, redondeado a 2. ÚNICA implementación:
/// la usan el subtotal de bloque y el total general (pantalla y Excel) — dos
/// redondeos distintos harían que el subtotal no cuadre con el total.
/// </summary>
internal static class Avance
{
    public static decimal Porcentaje(decimal acumulado, decimal contrato) =>
        contrato != 0 ? Math.Round(acumulado * 100 / contrato, 2) : 0;
}

/// <summary>Un bloque del certificado (básico, adicional, BED, …) con sus ítems y subtotales.</summary>
public class BloqueCertificadoVM
{
    public int CertificadoEstructuraId { get; set; }
    public int EstructuraCostosId { get; set; }
    public string Titulo { get; set; } = string.Empty;
    public int Orden { get; set; }
    public List<ItemCertificadoVM> Items { get; set; } = [];

    public decimal TotalMontoContrato { get; set; }
    public decimal TotalMontoAnterior { get; set; }
    public decimal TotalMontoMes { get; set; }
    public decimal TotalMontoAcumulado => TotalMontoAnterior + TotalMontoMes;
    public decimal PorcentajeAvance => Avance.Porcentaje(TotalMontoAcumulado, TotalMontoContrato);
}

/// <summary>
/// ViewModel completo de un certificado (para Cargar, Detalle y el Excel), con N bloques.
/// Datos del certificado aplanados (sin entidades EF): la UI no puede editar por
/// accidente algo trackeado ni acoplarse al esquema (auditoría 2026-07-20, M7).
/// </summary>
public class CertificadoVM
{
    public int CertificadoId { get; set; }
    public int Numero { get; set; }
    public int Mes { get; set; }
    public int Anio { get; set; }
    public Models.Enums.EstadoCertificado Estado { get; set; }
    public DateTime FechaEmision { get; set; }
    public string? Observaciones { get; set; }
    public int ObraId { get; set; }
    public string ObraNombre { get; set; } = string.Empty;

    /// <summary>Token de concurrencia de la sesión de edición (viaja a GuardarItemsAsync).</summary>
    public byte[] RowVersion { get; set; } = [];

    public List<BloqueCertificadoVM> Bloques { get; set; } = [];

    public bool EsEditable => Estado == Models.Enums.EstadoCertificado.Borrador;

    // Totales generales (suma de bloques)
    public decimal TotalMontoContrato => Bloques.Sum(b => b.TotalMontoContrato);
    public decimal TotalMontoAnterior => Bloques.Sum(b => b.TotalMontoAnterior);
    public decimal TotalMontoMes => Bloques.Sum(b => b.TotalMontoMes);
    public decimal TotalMontoAcumulado => TotalMontoAnterior + TotalMontoMes;
    public decimal PorcentajeAvance => Avance.Porcentaje(TotalMontoAcumulado, TotalMontoContrato);
}

/// <summary>Estado de la grilla de carga del certificado (CertificadoCargar), testeable sin la página.</summary>
public static class CargaCertificado
{
    /// <summary>
    /// % del mes editables por bloque e ítem hoja (null = celda vacía), tomados de
    /// <paramref name="vm"/>, la versión recién leída de la base. Con una carga previa
    /// (<paramref name="anterior"/> y lo <paramref name="tipeado"/> sobre ella) se conserva
    /// solo lo que el usuario cambió respecto de lo que había visto. Agregar o quitar un
    /// bloque recarga el certificado con el token de concurrencia renovado: si se reponían
    /// TODOS los % de la sesión, el guardado siguiente pisaba sin conflicto lo que otro
    /// usuario hubiera guardado en el medio en los ítems que este no tocó.
    /// </summary>
    public static Dictionary<int, Dictionary<int, decimal?>> Porcentajes(CertificadoVM vm,
        CertificadoVM? anterior = null, IReadOnlyDictionary<int, Dictionary<int, decimal?>>? tipeado = null)
    {
        var vistos = anterior?.Bloques.ToDictionary(
            b => b.CertificadoEstructuraId,
            b => b.Items.Where(i => !i.EsAgrupador).ToDictionary(i => i.ItemEstructuraId, i => i.PorcentajeMes ?? 0m));

        var resultado = new Dictionary<int, Dictionary<int, decimal?>>();
        foreach (var bloque in vm.Bloques)
        {
            var porItem = new Dictionary<int, decimal?>();
            foreach (var item in bloque.Items.Where(i => !i.EsAgrupador))
            {
                porItem[item.ItemEstructuraId] =
                    tipeado is not null && vistos is not null
                    && tipeado.TryGetValue(bloque.CertificadoEstructuraId, out var tipeadoBloque)
                    && tipeadoBloque.TryGetValue(item.ItemEstructuraId, out var escrito)
                    && vistos.TryGetValue(bloque.CertificadoEstructuraId, out var vistoBloque)
                    && vistoBloque.TryGetValue(item.ItemEstructuraId, out var visto)
                    && (escrito ?? 0m) != visto
                        ? escrito
                        : item.PorcentajeMes is decimal p && p != 0 ? p : (decimal?)null;
            }
            resultado[bloque.CertificadoEstructuraId] = porItem;
        }
        return resultado;
    }

    /// <summary>
    /// Ítems cuyo % tipeado difiere de lo guardado (vacío y 0 son lo mismo): el contador
    /// «N cambios sin guardar» de la carga y el aviso al salir de la página.
    /// </summary>
    public static int CambiosSinGuardar(CertificadoVM vm, IReadOnlyDictionary<int, Dictionary<int, decimal?>> tipeado) =>
        vm.Bloques.Sum(bloque => tipeado.TryGetValue(bloque.CertificadoEstructuraId, out var porItem)
            ? bloque.Items.Count(i => !i.EsAgrupador
                && (porItem.GetValueOrDefault(i.ItemEstructuraId) ?? 0m) != (i.PorcentajeMes ?? 0m))
            : 0);

    /// <summary>
    /// Monto del mes según lo <paramref name="tipeado"/>: el de cada ítem, el de cada rubro y
    /// el subtotal del bloque. Antes solo la celda del ítem seguía lo tipeado; los rubros y el
    /// subtotal mostraban lo guardado y no se movían hasta guardar. La fórmula es la misma con
    /// que guarda GuardarItemsAsync (CertificadoService.MovimientoDeMes).
    /// </summary>
    public static MontosDelMes MontosMes(BloqueCertificadoVM bloque, IReadOnlyDictionary<int, decimal?> tipeado)
    {
        var porItem = bloque.Items.Where(i => !i.EsAgrupador).ToDictionary(
            i => i.ItemEstructuraId,
            i => Services.CertificadoService.MovimientoDeMes(i.CantidadContrato, i.PUBasico, i.MontoContrato,
                tipeado.GetValueOrDefault(i.ItemEstructuraId) ?? 0m).Monto);
        var porRubro = Components.Shared.Arbol.SumaPorAgrupador(bloque.Items,
            i => i.AgrupadorPadreId, i => i.ItemEstructuraId, i => i.EsAgrupador,
            i => porItem.GetValueOrDefault(i.ItemEstructuraId));
        return new MontosDelMes(porItem, porRubro, porItem.Values.Sum());
    }

    /// <summary>Montos del mes de un bloque en la carga (ver <see cref="MontosMes"/>).</summary>
    public sealed record MontosDelMes(
        IReadOnlyDictionary<int, decimal> PorItem, IReadOnlyDictionary<int, decimal> PorRubro, decimal Subtotal)
    {
        /// <summary>Monto del mes de la fila: el del ítem, o la suma de sus ítems si es un rubro.</summary>
        public decimal De(ItemCertificadoVM item) =>
            (item.EsAgrupador ? PorRubro : PorItem).GetValueOrDefault(item.ItemEstructuraId);
    }
}

/// <summary>
/// Fila del listado de certificados de una obra: proyección de solo lectura sin
/// entidades EF (la grilla bindea esto; las acciones navegan/eliminan por Id).
/// </summary>
public class CertificadoListItemVM
{
    public int Id { get; set; }
    public int Numero { get; set; }
    public int Mes { get; set; }
    public int Anio { get; set; }
    public Models.Enums.EstadoCertificado Estado { get; set; }
    public DateTime FechaEmision { get; set; }
    public string? Observaciones { get; set; }

    /// <summary>Columna «Período» («Enero 2026»): lo que se ve y lo que ofrece su filtro.</summary>
    public string Periodo => $"{Components.Shared.Fmt.MesNombreSeguro(Mes)} {Anio}";

    /// <summary>Orden cronológico del período (el texto ordenaría por nombre de mes).</summary>
    public int PeriodoOrden => Anio * 100 + Mes;

    /// <summary>Token de concurrencia de la fila: viaja al DELETE del certificado.</summary>
    public byte[] RowVersion { get; set; } = [];

    /// <summary>Títulos de los bloques ya unidos con ", " (columna "Bloques").</summary>
    public string Bloques { get; set; } = string.Empty;

    /// <summary>
    /// Cerrado o Aprobado: la fila no admite eliminación (gating del botón Eliminar;
    /// la regla vive en <see cref="CertificadoValidator.EsCerrado"/>).
    /// </summary>
    public bool EsCerrado => CertificadoValidator.EsCerrado(Estado);
}

/// <summary>Opción de estructura de costos para dropdowns (alta de certificado, agregar bloque).</summary>
public class EstructuraOpcionVM
{
    public int Id { get; set; }
    public string Nombre { get; set; } = string.Empty;
}

/// <summary>
/// Buffer de edición del alta de certificado: el form bindea esto (no la entidad EF)
/// y CertificadoService.CrearAsync arma una entidad NUEVA por intento — un retry tras
/// un fallo no puede arrastrar el bloque agregado en el intento anterior.
/// </summary>
public class CertificadoNuevoVM
{
    public int Numero { get; set; }
    public int Mes { get; set; }
    public int Anio { get; set; }
    public int EstructuraCostosId { get; set; }
    public DateTime FechaEmision { get; set; }
    public string? Observaciones { get; set; }
}

/// <summary>Contexto de la página de alta: datos de la obra, estructuras elegibles y el form pre-cargado.</summary>
public class CertificadoAltaVM
{
    public int ObraId { get; set; }
    public string ObraNombre { get; set; } = string.Empty;
    public string NumeroLicitacion { get; set; } = string.Empty;
    public List<EstructuraOpcionVM> Estructuras { get; set; } = [];
    public CertificadoNuevoVM Form { get; set; } = new();
}
