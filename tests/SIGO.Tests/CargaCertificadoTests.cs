using SIGO.Models.ViewModels;

namespace SIGO.Tests;

/// <summary>
/// Estado de la grilla de carga al recargar el certificado (agregar o quitar un bloque):
/// se conserva solo lo que el usuario tipeó; lo demás sale de la versión recién leída, que
/// puede traer lo que otro usuario guardó en el medio.
/// </summary>
public class CargaCertificadoTests
{
    private const int Bloque = 10;
    private const int ItemA = 1, ItemB = 2, ItemC = 3, Rubro = 9;

    /// <summary>Certificado con un bloque: un rubro y tres hojas con el % del mes guardado.</summary>
    private static CertificadoVM Vm(decimal? pctA, decimal? pctB, decimal? pctC, int bloque = Bloque) => new()
    {
        Bloques =
        [
            new BloqueCertificadoVM
            {
                CertificadoEstructuraId = bloque,
                Items =
                [
                    new ItemCertificadoVM { ItemEstructuraId = Rubro, EsAgrupador = true },
                    new ItemCertificadoVM { ItemEstructuraId = ItemA, AgrupadorPadreId = Rubro, PorcentajeMes = pctA },
                    new ItemCertificadoVM { ItemEstructuraId = ItemB, AgrupadorPadreId = Rubro, PorcentajeMes = pctB },
                    new ItemCertificadoVM { ItemEstructuraId = ItemC, AgrupadorPadreId = Rubro, PorcentajeMes = pctC }
                ]
            }
        ]
    };

    [Fact]
    public void PrimeraCarga_TomaLoGuardadoYLosCerosQuedanVacios()
    {
        var pct = CargaCertificado.Porcentajes(Vm(10m, 0m, null));

        Assert.Equal(new Dictionary<int, decimal?> { [ItemA] = 10m, [ItemB] = null, [ItemC] = null }, pct[Bloque]);
    }

    [Fact]
    public void Recarga_ConservaLoTipeadoYTomaLoQueOtroGuardoEnLoDemas()
    {
        var anterior = Vm(10m, 20m, null);
        var tipeado = CargaCertificado.Porcentajes(anterior);
        tipeado[Bloque][ItemA] = 15m;            // el usuario cambia A
        tipeado[Bloque][ItemC] = null;           // y deja C como estaba (vacío)

        // Otro usuario guardó en el medio: B pasó a 25 y C a 5.
        var recargado = Vm(10m, 25m, 5m);

        var pct = CargaCertificado.Porcentajes(recargado, anterior, tipeado);

        Assert.Equal(15m, pct[Bloque][ItemA]);   // lo tipeado sobrevive a la recarga
        Assert.Equal(25m, pct[Bloque][ItemB]);   // antes se reponía el 20 viejo y el próximo
        Assert.Equal(5m, pct[Bloque][ItemC]);    // guardado pisaba lo del otro usuario
    }

    [Fact]
    public void Recarga_SiElUsuarioTipeoElMismoItemQueOtroGuardo_GanaLoTipeado()
    {
        // Lo que el usuario cambió a propósito no se descarta: el próximo guardado lo aplica
        // (es su carga), aunque otro usuario haya guardado otro valor en el medio.
        var anterior = Vm(10m, null, null);
        var tipeado = CargaCertificado.Porcentajes(anterior);
        tipeado[Bloque][ItemA] = 15m;

        var pct = CargaCertificado.Porcentajes(Vm(12m, null, null), anterior, tipeado);

        Assert.Equal(15m, pct[Bloque][ItemA]);
    }

    [Fact]
    public void Recarga_BorrarUnValorTambienEsCambio()
    {
        var anterior = Vm(10m, null, null);
        var tipeado = CargaCertificado.Porcentajes(anterior);
        tipeado[Bloque][ItemA] = null;

        var pct = CargaCertificado.Porcentajes(Vm(10m, null, null), anterior, tipeado);

        Assert.Null(pct[Bloque][ItemA]);
    }

    [Fact]
    public void CambiosSinGuardar_CuentaLosItemsQueDifierenDeLoGuardado()
    {
        var vm = Vm(10m, 0m, null);
        var tipeado = CargaCertificado.Porcentajes(vm);
        Assert.Equal(0, CargaCertificado.CambiosSinGuardar(vm, tipeado)); // recién cargado: nada

        tipeado[Bloque][ItemA] = 12m;   // cambio
        tipeado[Bloque][ItemB] = 0m;    // 0 y vacío son lo mismo: no cuenta
        tipeado[Bloque][ItemC] = 5m;    // cambio
        Assert.Equal(2, CargaCertificado.CambiosSinGuardar(vm, tipeado));

        tipeado[Bloque][ItemA] = 10m;   // volver al valor guardado deja de contar
        Assert.Equal(1, CargaCertificado.CambiosSinGuardar(vm, tipeado));
    }

    [Fact]
    public void CambiosSinGuardar_TrasGuardarYReleerDaCero()
    {
        // La carga ya no navega al detalle tras guardar: relee y el contador tiene que
        // volver a cero sin ningún flag aparte.
        var tipeado = CargaCertificado.Porcentajes(Vm(10m, null, null));
        tipeado[Bloque][ItemA] = 15m;
        tipeado[Bloque][ItemC] = 3m;

        var releido = Vm(15m, null, 3m);
        Assert.Equal(0, CargaCertificado.CambiosSinGuardar(releido, CargaCertificado.Porcentajes(releido)));
    }

    [Fact]
    public void Recarga_BloqueNuevoSaleDeLaBaseYElQuitadoDesaparece()
    {
        var anterior = Vm(10m, null, null);
        var tipeado = CargaCertificado.Porcentajes(anterior);
        tipeado[Bloque][ItemA] = 30m;

        // El bloque 10 se quitó y apareció el 20 (mismos ítems, otro bloque).
        var pct = CargaCertificado.Porcentajes(Vm(7m, null, null, bloque: 20), anterior, tipeado);

        Assert.False(pct.ContainsKey(Bloque));
        Assert.Equal(7m, pct[20][ItemA]);
    }

    [Fact]
    public void MontosMes_RubrosYSubtotalSiguenLoTipeado()
    {
        // Antes solo la celda del ítem seguía lo tipeado: los rubros y el subtotal mostraban lo
        // guardado (acá 0) hasta guardar. Rubro 9 contiene a A y al rubro 8, que contiene a B;
        // C está suelto en el bloque.
        const int Subrubro = 8;
        var bloque = new BloqueCertificadoVM
        {
            CertificadoEstructuraId = Bloque,
            Items =
            [
                new ItemCertificadoVM { ItemEstructuraId = Rubro, EsAgrupador = true },
                new ItemCertificadoVM { ItemEstructuraId = ItemA, AgrupadorPadreId = Rubro, CantidadContrato = 10m, PUBasico = 100m },
                new ItemCertificadoVM { ItemEstructuraId = Subrubro, AgrupadorPadreId = Rubro, EsAgrupador = true },
                new ItemCertificadoVM { ItemEstructuraId = ItemB, AgrupadorPadreId = Subrubro, MontoContrato = 2000m },
                new ItemCertificadoVM { ItemEstructuraId = ItemC, CantidadContrato = 4m, PUBasico = 25m }
            ]
        };
        var tipeado = new Dictionary<int, decimal?> { [ItemA] = 50m, [ItemB] = 10m, [ItemC] = null };

        var mes = CargaCertificado.MontosMes(bloque, tipeado);

        Assert.Equal(500m, mes.De(bloque.Items[1]));   // 10 × 50 % × 100
        Assert.Equal(200m, mes.De(bloque.Items[3]));   // sin cantidad: 10 % del monto de contrato
        Assert.Equal(0m, mes.De(bloque.Items[4]));     // vacío
        Assert.Equal(200m, mes.De(bloque.Items[2]));   // subrubro: B
        Assert.Equal(700m, mes.De(bloque.Items[0]));   // rubro: A + subrubro
        Assert.Equal(700m, mes.Subtotal);              // ítems, sin contar los rubros dos veces
    }
}
