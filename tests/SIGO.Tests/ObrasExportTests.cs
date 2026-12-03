using ClosedXML.Excel;
using Microsoft.AspNetCore.Mvc;
using SIGO.Controllers;
using SIGO.Models;
using SIGO.Services;

namespace SIGO.Tests;

/// <summary>
/// Excel del listado de obras contra LocalDB: exporta las obras que manda la grilla, en su
/// orden y con todos los datos de la ficha; sin ids, todas por nombre.
/// </summary>
public class ObrasExportTests(LocalDbFixture fx) : IClassFixture<LocalDbFixture>
{
    private ObrasExportController Controller() =>
        new(new ObraService(new TestDbFactory(fx.Options), new FakeCurrentUser(Roles.CCyR)));

    private async Task<int> CrearObraAsync(Obra obra)
    {
        await using var db = fx.CrearContexto();
        db.Obras.Add(obra);
        await db.SaveChangesAsync();
        return obra.Id;
    }

    private static Obra Obra(string nombre) => new()
    {
        Nombre = $"{nombre} {Guid.NewGuid():N}", NumeroLicitacion = "LP EXP", PresupuestoOficial = 1000m
    };

    /// <summary>Descarga el Excel y devuelve el libro con el nombre del archivo.</summary>
    private async Task<(XLWorkbook Libro, string Archivo)> DescargarAsync(string? obras)
    {
        var archivo = Assert.IsType<FileContentResult>(await Controller().Listado(obras));
        Assert.Equal(ExcelHelpers.ContentType, archivo.ContentType);
        return (new XLWorkbook(new MemoryStream(archivo.FileContents)), archivo.FileDownloadName);
    }

    private static int Columna(IXLWorksheet ws, string encabezado) =>
        ws.Row(1).CellsUsed().Single(c => c.GetString() == encabezado).Address.ColumnNumber;

    private static List<string> Nombres(IXLWorksheet ws)
    {
        var col = Columna(ws, "Obra");
        return ws.Column(col).CellsUsed().Skip(1).Select(c => c.GetString()).ToList();
    }

    [Fact]
    public async Task Listado_ConIds_SoloEsasEnElOrdenDeLaGrillaConLosDatosDeLaFicha()
    {
        Usuario director;
        await using (var db = fx.CrearContexto())
        {
            director = new Usuario { WindowsUser = $@"TEST\dir{Guid.NewGuid():N}", Nombre = "Directora Usuario" };
            db.Usuarios.Add(director);
            await db.SaveChangesAsync();
        }

        var a = Obra("Alfa");
        a.Contratista = "Constructora Sur";
        a.DirectorUsuarioId = director.Id;
        a.DirectorObra = "Texto que pierde con el usuario";
        a.PresupuestoOficial = 1234567.89m;
        a.PresupuestoOficialUSD = 0m;   // en 0 la ficha no lo muestra: celda vacía
        a.FechaActaInicio = new DateTime(2024, 3, 1);
        a.IFActaInicio = "IF-2024-001";
        a.FechaFinalContrato = DateTime.Today.AddYears(1);
        var idA = await CrearObraAsync(a);

        var b = Obra("Beta");
        b.DirectorObra = "Director en texto";
        b.PresupuestoAdjudicadoEUR = 500.5m;
        b.PlazoObra = "540";
        var idB = await CrearObraAsync(b);

        await CrearObraAsync(Obra("Fuera"));

        // Orden de la grilla: Beta antes que Alfa (contrario al nombre). Un id repetido no
        // duplica la fila y la obra que no vino no se exporta.
        var (wb, archivo) = await DescargarAsync($"{idB},{idA},{idB}");
        using var _ = wb;
        var ws = wb.Worksheet("Obras");

        Assert.Equal($"Obras_{DateTime.Today:yyyyMMdd}.xlsx", archivo);
        Assert.Equal([b.Nombre, a.Nombre], Nombres(ws));
        Assert.True(ws.SheetView.SplitRow == 1);   // encabezado fijo
        Assert.NotNull(ws.AutoFilter.Range);

        const int filaB = 2, filaA = 3;
        Assert.Equal("Constructora Sur", ws.Cell(filaA, Columna(ws, "Contratista")).GetString());
        Assert.Equal("Directora Usuario", ws.Cell(filaA, Columna(ws, "Director de Obra")).GetString());
        Assert.Equal("Director en texto", ws.Cell(filaB, Columna(ws, "Director de Obra")).GetString());
        Assert.Equal("Vigente", ws.Cell(filaA, Columna(ws, "Estado")).GetString());
        Assert.Equal("Proyectada", ws.Cell(filaB, Columna(ws, "Estado")).GetString());

        var pesos = ws.Cell(filaA, Columna(ws, "Presupuesto oficial $"));
        Assert.Equal(1234567.89m, pesos.GetValue<decimal>());
        Assert.Equal(ExcelHelpers.FormatoMoneda, pesos.Style.NumberFormat.Format);
        Assert.True(ws.Cell(filaA, Columna(ws, "Presupuesto oficial US$")).IsEmpty());
        Assert.Equal(500.5m, ws.Cell(filaB, Columna(ws, "Presupuesto adjudicado €")).GetValue<decimal>());

        var acta = ws.Cell(filaA, Columna(ws, "Fecha Acta Inicio"));
        Assert.Equal(new DateTime(2024, 3, 1), acta.GetDateTime());
        Assert.Equal("dd/MM/yyyy", acta.Style.DateFormat.Format);
        Assert.True(ws.Cell(filaB, Columna(ws, "Fecha Acta Inicio")).IsEmpty());
        Assert.Equal("IF-2024-001", ws.Cell(filaA, Columna(ws, "IF Acta Inicio")).GetString());
        // El plazo es texto libre: no se convierte a número.
        Assert.True(ws.Cell(filaB, Columna(ws, "Plazo de Obra")).Value.IsText);
    }

    [Fact]
    public async Task Listado_SinIds_TodasPorNombre()
    {
        var zeta = Obra("Zeta");
        var alfa = Obra("Alfa");
        await CrearObraAsync(zeta);
        await CrearObraAsync(alfa);

        using var wb = (await DescargarAsync(null)).Libro;

        var nombres = Nombres(wb.Worksheet("Obras"));
        Assert.Contains(alfa.Nombre, nombres);
        Assert.Contains(zeta.Nombre, nombres);
        Assert.True(nombres.IndexOf(alfa.Nombre) < nombres.IndexOf(zeta.Nombre));
    }

    [Theory]
    [InlineData("3, x,1,,2", new[] { 3, 1, 2 })]
    [InlineData("", null)]
    [InlineData("a,b", null)]
    public void ParseIds_RespetaElOrdenEIgnoraLoInvalido(string csv, int[]? esperado)
    {
        Assert.Equal(esperado, ExcelHelpers.ParseIds(csv)?.ToArray());
    }
}
