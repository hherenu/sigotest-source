using ClosedXML.Excel;

namespace SIGO.Controllers;

/// <summary>
/// Piezas comunes de los exports a Excel. Los layouts de certificados y ponderación
/// son deliberadamente distintos (columnas, colores, jerarquías), así que acá vive
/// solo lo objetivamente compartido: content-type, serialización y formato de moneda.
/// </summary>
public static class ExcelHelpers
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string FormatoMoneda = "#,##0.00";
    /// <summary>Cantidades y precios unitarios: 2 decimales como mínimo y hasta 4, como Fmt.HastaN4 en pantalla.</summary>
    public const string FormatoCantidad = "#,##0.00##";

    public static byte[] ToBytes(XLWorkbook wb)
    {
        using var stream = new MemoryStream();
        wb.SaveAs(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Ids que la grilla manda en la URL ("3,1,2"), en su orden. null si no vino ninguno
    /// válido: el export toma entonces todas las filas.
    /// </summary>
    public static List<int>? ParseIds(string? csv)
    {
        if (string.IsNullOrWhiteSpace(csv)) return null;
        var ids = new List<int>();
        foreach (var parte in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (int.TryParse(parte, out var id)) ids.Add(id);
        return ids.Count > 0 ? ids : null;
    }
}
