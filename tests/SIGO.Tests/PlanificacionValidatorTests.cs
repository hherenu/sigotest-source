using SIGO.Models;
using SIGO.Models.Enums;
using SIGO.Services.Validaciones;

namespace SIGO.Tests;

/// <summary>
/// Máquina de estados del circuito de planificación, pura en PlanificacionValidator.
/// </summary>
public class PlanificacionValidatorTests
{
    [Theory]
    [InlineData(EstadoPlanificacion.Pendiente, true)]
    [InlineData(EstadoPlanificacion.EnRevision, true)]
    [InlineData(EstadoPlanificacion.Cargada, false)]
    [InlineData(EstadoPlanificacion.Aprobada, false)]
    public void EditarGrilla_SoloPendienteOEnRevision(EstadoPlanificacion estado, bool pasa) =>
        Assert.Equal(pasa, PlanificacionValidator.EditarGrilla(estado) is null);

    [Fact]
    public void EditarGrilla_Rechazo_NombraElEstadoYElCaminoDeVuelta()
    {
        var error = PlanificacionValidator.EditarGrilla(EstadoPlanificacion.Aprobada);
        Assert.Contains("está Aprobada", error);
        Assert.Contains("enviarlo a revisión", error);
    }

    [Fact]
    public void AgregarBloque_SegundaBasica_Rechaza()
    {
        Assert.Equal("La obra básica ya existe en el plan.",
            PlanificacionValidator.AgregarBloque(TipoAutorizante.Basica, yaTieneBasica: true));
        Assert.Null(PlanificacionValidator.AgregarBloque(TipoAutorizante.Basica, yaTieneBasica: false));
        // Adicionales/BED no tienen tope: la unicidad de la básica no los alcanza.
        Assert.Null(PlanificacionValidator.AgregarBloque(TipoAutorizante.Adicional, yaTieneBasica: true));
    }

    [Theory]
    [InlineData(EstadoPlanificacion.Pendiente, true)]
    [InlineData(EstadoPlanificacion.EnRevision, true)]
    [InlineData(EstadoPlanificacion.Cargada, false)]
    [InlineData(EstadoPlanificacion.Aprobada, false)]
    public void MarcarCargada_SoloDesdePendienteOEnRevision(EstadoPlanificacion estado, bool pasa) =>
        Assert.Equal(pasa, PlanificacionValidator.MarcarCargada(estado, cantidadBloques: 1) is null);

    [Fact]
    public void MarcarCargada_SinBloques_Rechaza() =>
        Assert.Equal("El plan no tiene bloques cargados.",
            PlanificacionValidator.MarcarCargada(EstadoPlanificacion.Pendiente, cantidadBloques: 0));

    [Theory]
    [InlineData(EstadoPlanificacion.Cargada, true)]
    [InlineData(EstadoPlanificacion.Aprobada, true)]  // salida de una aprobación por error
    [InlineData(EstadoPlanificacion.Pendiente, false)]
    [InlineData(EstadoPlanificacion.EnRevision, false)]
    public void EnviarARevision_SoloDesdeCargadaOAprobada(EstadoPlanificacion estado, bool pasa) =>
        Assert.Equal(pasa, PlanificacionValidator.EnviarARevision(estado, "motivo válido") is null);

    // Espejo server del RequiredValidator del form: Radzen deja pasar los espacios.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EnviarARevision_SinMotivo_Rechaza(string? motivo) =>
        Assert.Contains("motivo", PlanificacionValidator.EnviarARevision(EstadoPlanificacion.Cargada, motivo));

    [Fact]
    public void Aprobar_SoloDesdeCargada()
    {
        Assert.Null(PlanificacionValidator.Aprobar(EstadoPlanificacion.Cargada));
        Assert.NotNull(PlanificacionValidator.Aprobar(EstadoPlanificacion.Pendiente));
    }

    [Fact]
    public void TomarConocimiento_SoloAprobadaYUnaVezPorCiclo()
    {
        Assert.Null(PlanificacionValidator.TomarConocimiento(EstadoPlanificacion.Aprobada, fechaTomaConocimiento: null));

        Assert.Equal("Solo se puede tomar conocimiento de un plan Aprobado.",
            PlanificacionValidator.TomarConocimiento(EstadoPlanificacion.Cargada, null));

        Assert.Equal("La toma de conocimiento de este ciclo ya fue registrada.",
            PlanificacionValidator.TomarConocimiento(EstadoPlanificacion.Aprobada, DateTime.UtcNow));
    }

    // ── Presupuesto de la obra y tope del 50% para adicionales/BED ─────────────

    [Fact]
    public void ObraEnPlanificacion_SoloRechazaProyectada()
    {
        Assert.Contains("Proyectada", PlanificacionValidator.ObraEnPlanificacion("Proyectada"));
        Assert.Null(PlanificacionValidator.ObraEnPlanificacion("Vigente"));
        Assert.Null(PlanificacionValidator.ObraEnPlanificacion("Proceso Licitatorio"));
    }

    [Fact]
    public void PresupuestoObra_SinPresupuesto_Rechaza()
    {
        Assert.Contains("no tiene presupuesto oficial",
            PlanificacionValidator.PresupuestoObra(new PresupuestosObra(0m, null, null, null, null, null)));
        Assert.Null(PlanificacionValidator.PresupuestoObra(new PresupuestosObra(1m, null, null, null, null, null)));
    }

    [Fact]
    public void AdicionalSobreLimite_AvisaSoloPorEncimaDel50PorCiento()
    {
        // Hasta el 50% inclusive no avisa; por encima, avisa con el bloque, la moneda, el importe y el tope.
        Assert.Null(PlanificacionValidator.AdicionalSobreLimite("Adicional N°1", Moneda.Pesos, 500m, 1000m, "Presupuesto oficial"));
        var aviso = PlanificacionValidator.AdicionalSobreLimite("Adicional N°1", Moneda.USD, 500.01m, 1000m, "Presupuesto adjudicado");
        Assert.Contains("Adicional N°1 en USD", aviso);
        Assert.Contains("supera el 50% del presupuesto adjudicado", aviso);
    }

    [Fact]
    public void AdicionalSobreLimite_SinPresupuestoEnLaMoneda_NoCompara() =>
        Assert.Null(PlanificacionValidator.AdicionalSobreLimite("BED N°1", Moneda.EUR, 999m, 0m, "Presupuesto oficial"));

    // ── Meses fuera del plazo de la obra ───────────────────────────────────────

    [Theory]
    [InlineData(2030, 2, true)]   // antes del mes de inicio
    [InlineData(2030, 3, false)]  // mes de inicio, aunque el acta sea del 15
    [InlineData(2031, 6, false)]  // mes de fin, aunque termine el 10
    [InlineData(2031, 7, true)]
    [InlineData(2032, 1, true)]   // se compara (año, mes), no el mes suelto
    public void FueraDePlazo_ComparaPorMes(int anio, int mes, bool fuera) =>
        Assert.Equal(fuera, PlanificacionValidator.FueraDePlazo(anio, mes, new DateTime(2030, 3, 15), new DateTime(2031, 6, 10)));

    [Fact]
    public void FueraDePlazo_UnExtremoSinFechaNoLimita()
    {
        Assert.False(PlanificacionValidator.FueraDePlazo(2000, 1, null, new DateTime(2031, 6, 10)));
        Assert.False(PlanificacionValidator.FueraDePlazo(2050, 1, new DateTime(2030, 3, 15), null));
        // Fin anterior al inicio: queda el mes de inicio, como en la grilla.
        Assert.False(PlanificacionValidator.FueraDePlazo(2030, 3, new DateTime(2030, 3, 15), new DateTime(2029, 1, 1)));
        Assert.True(PlanificacionValidator.FueraDePlazo(2030, 4, new DateTime(2030, 3, 15), new DateTime(2029, 1, 1)));
    }

    [Fact]
    public void MesesFueraDePlazo_EnumeraPorBloqueSoloLosDeAfuera()
    {
        var fin = new DateTime(2030, 6, 30);
        Assert.Null(PlanificacionValidator.MesesFueraDePlazo([("Obra Básica", 2030, 6)], null, fin));
        Assert.Equal(
            "Hay montos en meses fuera del plazo de la obra: hay que redistribuirlos. Obra Básica: 07/2030, 08/2030; BED N°1: 01/2031.",
            PlanificacionValidator.MesesFueraDePlazo(
                [("Obra Básica", 2030, 8), ("Obra Básica", 2030, 7), ("Obra Básica", 2030, 7), ("Obra Básica", 2030, 5),
                 ("Adicional N°1", 2030, 6), ("BED N°1", 2031, 1)], null, fin));
    }

    [Fact]
    public void AvisoCambioDePlazo_SumaPorMesYMoneda_YAcotaLaLista()
    {
        Assert.Null(PlanificacionValidator.AvisoCambioDePlazo([]));

        var aviso = PlanificacionValidator.AvisoCambioDePlazo(
            [(2030, 8, Moneda.Pesos, 5m), (2030, 7, Moneda.USD, 3m), (2030, 7, Moneda.Pesos, 1000m), (2030, 7, Moneda.Pesos, 500m)]);
        Assert.Contains("07/2030 ($ 1.500,00 y US$ 3,00); 08/2030 ($ 5,00). ", aviso);

        var largo = PlanificacionValidator.AvisoCambioDePlazo(
            Enumerable.Range(0, 14).Select(i => (2030 + i / 12, i % 12 + 1, Moneda.Pesos, 1m)));
        Assert.Contains("12/2030 ($ 1,00) y 2 mes(es) más.", largo);
        Assert.DoesNotContain("01/2031", largo);
    }

    // ── Mes del anticipo ≤ mes de inicio de la obra ────────────────────────────

    private const string Acta = "mes del acta de inicio";

    [Theory]
    [InlineData(2029, 12)] // anterior: el anticipo suele pagarse antes del inicio
    [InlineData(2030, 3)]  // el mismo mes de inicio
    public void MesAnticipo_HastaElMesDeInicio_Pasa(int anio, int mes) =>
        Assert.Null(PlanificacionValidator.MesAnticipo([("Obra Básica", anio, mes)], inicioAnio: 2030, inicioMes: 3, Acta));

    [Fact]
    public void MesAnticipo_SinMes_NoValida() =>
        // Datos anteriores a la mejora (anticipo sin mes) no bloquean.
        Assert.Null(PlanificacionValidator.MesAnticipo([("Obra Básica", null, null)], inicioAnio: 2030, inicioMes: 3, Acta));

    [Theory]
    [InlineData(2030, 4)]  // mes siguiente
    [InlineData(2031, 1)]  // año siguiente con mes menor: se compara (año, mes), no el mes suelto
    public void MesAnticipo_Posterior_Rechaza(int anio, int mes)
    {
        var error = PlanificacionValidator.MesAnticipo([("Obra Básica", anio, mes)], inicioAnio: 2030, inicioMes: 3, Acta);
        Assert.Equal(
            $"El mes del anticipo no puede ser posterior al mes del acta de inicio (03/2030). Obra Básica: {mes:00}/{anio}.",
            error);
    }

    [Fact]
    public void MesAnticipo_NombraElDatoDelQueSaleElInicio() =>
        // Sin acta manda la fecha de contrato, y el mensaje lo dice (el usuario tiene que
        // saber qué corregir).
        Assert.Contains("posterior al mes de la fecha de contrato (03/2030)",
            PlanificacionValidator.MesAnticipo([("Obra Básica", 2030, 4)], inicioAnio: 2030, inicioMes: 3,
                "mes de la fecha de contrato"));

    [Fact]
    public void MesAnticipo_EnumeraSoloLosBloquesTardios()
    {
        var error = PlanificacionValidator.MesAnticipo(
            [("Obra Básica", 2030, 3), ("Adicional N°1", 2030, 5), ("BED N°1", 2030, 6)],
            inicioAnio: 2030, inicioMes: 3, Acta);
        Assert.Contains("Adicional N°1: 05/2030; BED N°1: 06/2030.", error);
        Assert.DoesNotContain("Obra Básica", error);
    }

    // ── Autorizado vs Planificado, con economías (autorizado y meses en negativo) ──

    [Theory]
    [InlineData(100, 30, 1)]     // falta
    [InlineData(100, 150, -1)]   // de más
    [InlineData(100, 100, 0)]
    [InlineData(-100, 0, 1)]     // economía sin meses: falta, no excede
    [InlineData(-100, -30, 1)]
    [InlineData(-100, -150, -1)]
    [InlineData(-100, 50, 1)]    // meses cargados con el signo equivocado
    [InlineData(-100, -100, 0)]
    [InlineData(0, 50, -1)]      // sin autorizado, todo está de más
    [InlineData(0, -50, -1)]
    [InlineData(0, 0, 0)]
    public void Pendiente_SeMideEnElSentidoDelAutorizado(int autorizado, int planificado, int signo) =>
        Assert.Equal(signo, Math.Sign(PlanificacionValidator.Pendiente(autorizado, autorizado - planificado)));

    [Fact]
    public void Balanceado_NombraElDesvioConElSignoDeLoPlanificado()
    {
        Assert.Null(PlanificacionValidator.Balanceado([("BED N°1", Moneda.Pesos, -100m, 0m)]));

        var error = PlanificacionValidator.Balanceado(
        [
            ("Obra Básica", Moneda.Pesos, 100m, 70m),
            ("Adicional N°1", Moneda.Pesos, 100m, -50m),
            ("BED N°1", Moneda.Pesos, -100m, -70m),
            ("BED N°2", Moneda.Pesos, -100m, 50m)
        ]);
        Assert.Contains($"Obra Básica en Pesos: falta planificar {70m:N2}", error);
        Assert.Contains($"Adicional N°1 en Pesos: planificado de más {50m:N2}", error);
        Assert.Contains($"BED N°1 en Pesos: falta planificar {-70m:N2}", error);
        Assert.Contains($"BED N°2 en Pesos: planificado de más {-50m:N2}", error);
    }
}
