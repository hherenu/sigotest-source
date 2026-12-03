using Microsoft.AspNetCore.Mvc;
using ClosedXML.Excel;
using SIGO.Components.Shared;
using SIGO.Models.Enums;
using SIGO.Models.ViewModels;
using SIGO.Services;

namespace SIGO.Controllers;

/// <summary>
/// Descarga a Excel del listado de obras: una fila por obra con todos los datos de su
/// ficha (expediente, presupuestos por moneda, director y fechas con sus IF).
/// </summary>
[Microsoft.AspNetCore.Authorization.Authorize(Roles = Roles.Certificaciones)]
public class ObrasExportController(ObraService service) : Controller
{
    // GET: /ObrasExport/Listado?obras=3,1,2
    // Los ids son los que muestra la grilla (búsqueda, filtros y orden); sin ids, todas.
    [HttpGet]
    public async Task<IActionResult> Listado(string? obras)
    {
        var lista = await service.ListarParaExportarAsync(ExcelHelpers.ParseIds(obras));
        return File(Crear(lista), ExcelHelpers.ContentType, $"Obras_{DateTime.Today:yyyyMMdd}.xlsx");
    }

    /// <summary>Encabezados en el orden de la ficha de la obra (ObraDetails).</summary>
    private static readonly string[] Encabezados =
    [
        "Licitación", "Obra", "Estado", "Antecedentes", "Contratista", "PUByC",
        "Director de Obra", "IF Designación",
        $"Presupuesto oficial {Fmt.Simbolo(Moneda.Pesos)}", $"Presupuesto oficial {Fmt.Simbolo(Moneda.USD)}",
        $"Presupuesto oficial {Fmt.Simbolo(Moneda.EUR)}",
        $"Presupuesto adjudicado {Fmt.Simbolo(Moneda.Pesos)}", $"Presupuesto adjudicado {Fmt.Simbolo(Moneda.USD)}",
        $"Presupuesto adjudicado {Fmt.Simbolo(Moneda.EUR)}",
        "Fecha Oferta", "Oferta Final (IF)", "Fecha Adjudicación", "IF Adjudicación",
        "Fecha Contrato", "IF Contrato", "Fecha Acta Inicio", "IF Acta Inicio",
        "Plazo de Obra", "Fecha Final Contrato"
    ];

    /// <summary>Ancho máximo de columna: un antecedente largo no debe ensanchar la hoja sin límite.</summary>
    private const double AnchoMaximo = 60;

    private static byte[] Crear(IReadOnlyList<ObraVM> obras)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Obras");

        for (var c = 0; c < Encabezados.Length; c++) ws.Cell(1, c + 1).Value = Encabezados[c];
        var cabecera = ws.Range(1, 1, 1, Encabezados.Length);
        cabecera.Style.Font.Bold = true;
        cabecera.Style.Fill.BackgroundColor = XLColor.LightGray;

        var r = 2;
        foreach (var o in obras)
        {
            var c = 1;
            Texto(ws.Cell(r, c++), o.NumeroLicitacion);
            Texto(ws.Cell(r, c++), o.Nombre);
            Texto(ws.Cell(r, c++), o.Estado);
            Texto(ws.Cell(r, c++), o.Antecedentes);
            Texto(ws.Cell(r, c++), o.Contratista);
            Texto(ws.Cell(r, c++), o.PUByC);
            Texto(ws.Cell(r, c++), o.DirectorNombre);
            Texto(ws.Cell(r, c++), o.IFDesignacion);
            Importe(ws.Cell(r, c++), o.PresupuestoOficial);
            Importe(ws.Cell(r, c++), o.PresupuestoOficialUSD);
            Importe(ws.Cell(r, c++), o.PresupuestoOficialEUR);
            Importe(ws.Cell(r, c++), o.PresupuestoAdjudicado);
            Importe(ws.Cell(r, c++), o.PresupuestoAdjudicadoUSD);
            Importe(ws.Cell(r, c++), o.PresupuestoAdjudicadoEUR);
            Fecha(ws.Cell(r, c++), o.FechaOferta);
            Texto(ws.Cell(r, c++), o.OfertaFinal);
            Fecha(ws.Cell(r, c++), o.FechaAdjudicacion);
            Texto(ws.Cell(r, c++), o.IFAdjudicacion);
            Fecha(ws.Cell(r, c++), o.FechaContrato);
            Texto(ws.Cell(r, c++), o.IFContrato);
            Fecha(ws.Cell(r, c++), o.FechaActaInicio);
            Texto(ws.Cell(r, c++), o.IFActaInicio);
            Texto(ws.Cell(r, c++), o.PlazoObra);
            Fecha(ws.Cell(r, c), o.FechaFinalContrato);
            r++;
        }

        ws.SheetView.FreezeRows(1);
        ws.Range(1, 1, Math.Max(r - 1, 1), Encabezados.Length).SetAutoFilter();
        ws.Columns(1, Encabezados.Length).AdjustToContents();
        foreach (var columna in ws.Columns(1, Encabezados.Length))
            if (columna.Width > AnchoMaximo) columna.Width = AnchoMaximo;

        return ExcelHelpers.ToBytes(wb);
    }

    private static void Texto(IXLCell celda, string? valor)
    {
        if (!string.IsNullOrWhiteSpace(valor)) celda.Value = valor;
    }

    /// <summary>Como la ficha: un importe en 0 o sin cargar queda vacío.</summary>
    private static void Importe(IXLCell celda, decimal? valor)
    {
        if (valor is not > 0) return;
        celda.Value = valor.Value;
        celda.Style.NumberFormat.Format = ExcelHelpers.FormatoMoneda;
    }

    private static void Fecha(IXLCell celda, DateTime? valor)
    {
        if (valor is null) return;
        celda.Value = valor.Value;
        celda.Style.DateFormat.Format = "dd/MM/yyyy";
    }
}
