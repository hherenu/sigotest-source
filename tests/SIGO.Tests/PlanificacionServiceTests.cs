using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SIGO.Models;
using SIGO.Models.Enums;
using SIGO.Models.ViewModels;
using SIGO.Services;

namespace SIGO.Tests;

/// <summary>
/// Máquina de estados de Planificación (Pendiente → Cargada → Aprobada con loop
/// EnRevision), bloques, grilla y notificaciones — contra LocalDB real, con un
/// sender de mails falso que registra (o falla a demanda).
/// </summary>
public class PlanificacionServiceTests(LocalDbFixture fx) : IClassFixture<LocalDbFixture>
{
    // ── fakes ────────────────────────────────────────────────────────────────

    private sealed class FakeEmailSender : IEmailSender
    {
        public List<(IReadOnlyCollection<string> Destinatarios, string Asunto, string Cuerpo)> Enviados { get; } = [];
        public bool Fallar { get; set; }

        public Task<int> EnviarAsync(IReadOnlyCollection<string> destinatarios, string asunto, string cuerpoHtml)
        {
            if (Fallar) throw new InvalidOperationException("SMTP caído (simulado).");
            Enviados.Add((destinatarios, asunto, cuerpoHtml));
            return Task.FromResult(destinatarios.Count);
        }
    }

    private sealed class FakeRecipients : IPlanNotificationRecipients
    {
        public Task<IReadOnlyCollection<string>> ConRolAsync(RolUsuario rol) =>
            Task.FromResult<IReadOnlyCollection<string>>([$"{rol.ToString().ToLower()}@test.local"]);

        public Task<IReadOnlyCollection<string>> DirectorDeObraAsync(int obraId) =>
            Task.FromResult<IReadOnlyCollection<string>>(["director@test.local"]);
    }

    private sealed class OptionsMonitorStub<T>(T valor) : IOptionsMonitor<T>
    {
        public T CurrentValue => valor;
        public T Get(string? name) => valor;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private (PlanificacionService Servicio, FakeEmailSender Mails) Crear(params string[] roles) =>
        CrearComo(@"TEST\tester", roles);

    private (PlanificacionService Servicio, FakeEmailSender Mails) CrearComo(string cuentaWindows, params string[] roles)
    {
        var mails = new FakeEmailSender();
        var servicio = new PlanificacionService(
            new TestDbFactory(fx.Options),
            new FakeCurrentUser(roles) { UserId = cuentaWindows },
            mails,
            new FakeRecipients(),
            new OptionsMonitorStub<CorreoOptions>(new CorreoOptions { BaseUrl = "http://test" }),
            NullLogger<PlanificacionService>.Instance);
        return (servicio, mails);
    }

    /// <summary>
    /// Obra mínima con plazo (participa de Planificación). Sin presupuesto (0) el circuito
    /// no puede avanzar: los tests que lo recorren lo cargan. <paramref name="proyectada"/>
    /// la deja sin plazo ni antecedentes (fuera del módulo).
    /// </summary>
    private async Task<int> CrearObraAsync(decimal presupuestoOficial = 0m, bool proyectada = false)
    {
        await using var db = fx.CrearContexto();
        var obra = new Obra
        {
            Nombre = $"Obra plan {Guid.NewGuid():N}", NumeroLicitacion = "LP PLAN",
            PresupuestoOficial = presupuestoOficial,
            FechaFinalContrato = proyectada ? null : new DateTime(2030, 12, 1)
        };
        db.Obras.Add(obra);
        await db.SaveChangesAsync();
        return obra.Id;
    }

    private static readonly List<PeriodoVM> PeriodosTest = [new(2030, 1), new(2030, 2)];

    /// <summary>
    /// Obra con presupuesto oficial + plan con Obra Básica balanceada (curva = presupuesto):
    /// el punto de partida para el circuito, que exige presupuesto cargado y balance.
    /// </summary>
    private async Task<(int ObraId, Planificacion Plan, Autorizante Basica)> CrearPlanBalanceadoAsync(
        PlanificacionService servicio, decimal presupuesto = 100m)
    {
        var obraId = await CrearObraAsync(presupuesto);
        var plan = await servicio.GetOrCreateAsync(obraId);
        var basica = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);
        await servicio.GuardarGrillaAsync(plan.Id,
            [new PlanMontoInput(basica.Id, ConceptoPlanMonto.Mensual, 2030, 1, Moneda.Pesos, presupuesto)],
            PeriodosTest);
        return (obraId, plan, basica);
    }

    // ── tests ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetOrCreate_CreaPendienteYEsIdempotente()
    {
        var obraId = await CrearObraAsync();
        var (servicio, _) = Crear(Roles.Admin);

        var plan1 = await servicio.GetOrCreateAsync(obraId);
        var plan2 = await servicio.GetOrCreateAsync(obraId);

        Assert.Equal(EstadoPlanificacion.Pendiente, plan1.Estado);
        Assert.Equal(plan1.Id, plan2.Id); // un solo plan por obra
    }

    [Fact]
    public async Task BuildVm_SinPlan_NoLoCrea_SeCreaConLaPrimeraEscritura()
    {
        // Antes mirar la página creaba el plan: la obra ya no se podía eliminar y en el
        // listado pasaba de «Sin iniciar» a «Pendiente».
        var obraId = await CrearObraAsync();
        var (lector, _) = Crear(Roles.Gerente);

        var vm = await lector.BuildVmAsync(obraId);

        Assert.Equal(0, vm.PlanificacionId);
        Assert.Equal(EstadoPlanificacion.Pendiente, vm.Estado);
        Assert.Empty(vm.Bloques);
        Assert.NotEmpty(vm.Periodos);
        await using (var db = fx.CrearContexto())
            Assert.False(await db.Planificaciones.AnyAsync(p => p.ObraId == obraId));
        Assert.Null((await lector.ListadoAsync()).Obras.Single(o => o.Id == obraId).EstadoPlan);

        // Crearlo es escribir: exige el rol de edición, y es idempotente.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => lector.CrearPlanAsync(obraId));
        Assert.Contains("permiso", ex.Message);
        var (editor, _) = Crear(Roles.Admin);
        var id = await editor.CrearPlanAsync(obraId);
        Assert.Equal(id, await editor.CrearPlanAsync(obraId));
        Assert.Equal(id, (await lector.BuildVmAsync(obraId)).PlanificacionId);
    }

    [Theory]
    [InlineData(true, true, true, "Acta de inicio")]
    [InlineData(false, true, true, "Fecha de contrato")]
    [InlineData(false, false, true, null)]
    [InlineData(true, false, false, "Acta de inicio")]
    public async Task BuildVm_TarjetaDePlazo_FechasDeInicioYFinDeLaObra(bool conActa, bool conContrato, bool conFin, string? origen)
    {
        // La tarjeta muestra las fechas de las que salen el primer y el último mes de la
        // grilla: el acta de inicio (si no, el contrato) y el fin de contrato vigente.
        DateTime? acta = conActa ? new DateTime(2030, 3, 15) : null;
        DateTime? contrato = conContrato ? new DateTime(2030, 2, 10) : null;
        DateTime? fin = conFin ? new DateTime(2031, 6, 30) : null;
        int obraId;
        await using (var db = fx.CrearContexto())
        {
            var obra = new Obra
            {
                Nombre = $"Obra plan {Guid.NewGuid():N}", NumeroLicitacion = "LP PLAN",
                FechaContrato = contrato, FechaActaInicio = acta, FechaFinalContrato = fin
            };
            db.Obras.Add(obra);
            await db.SaveChangesAsync();
            obraId = obra.Id;
        }
        var (servicio, _) = Crear(Roles.Gerente);

        var vm = await servicio.BuildVmAsync(obraId);

        var inicio = acta ?? contrato;
        Assert.Equal(inicio, vm.FechaInicio);
        Assert.Equal(origen, vm.FechaInicioOrigen);
        Assert.Equal(fin, vm.FechaFin);
        // El mes de inicio es el primero de la grilla y el de la regla del anticipo...
        if (inicio is DateTime i)
        {
            Assert.Equal(new PeriodoVM(i.Year, i.Month), vm.Inicio);
            Assert.Equal(new PeriodoVM(i.Year, i.Month), vm.Periodos.First());
        }
        else
            Assert.Null(vm.Inicio);
        // ...y el de fin, el último mes de la grilla.
        if (fin is DateTime f)
            Assert.Equal(new PeriodoVM(f.Year, f.Month), vm.Periodos.Last(p => !p.EsAnual));
        Assert.Equal(0, vm.CantidadProrrogas);
    }

    [Fact]
    public async Task BuildVm_TarjetaDePlazo_FinVigenteConProrrogas()
    {
        // CrearObraAsync deja el fin de contrato en dic/2030; dos prórrogas lo llevan a jun/2031.
        var obraId = await CrearObraAsync();
        var obras = new ObraService(new TestDbFactory(fx.Options), new FakeCurrentUser(Roles.Admin));
        await obras.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2031, 3, 31) });
        await obras.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2031, 6, 30) });
        var (servicio, _) = Crear(Roles.Gerente);

        var vm = await servicio.BuildVmAsync(obraId);

        Assert.Equal(new DateTime(2031, 6, 30), vm.FechaFin);
        Assert.Equal(2, vm.CantidadProrrogas);
        Assert.Equal(new PeriodoVM(2031, 6), vm.Periodos.Last(p => !p.EsAnual));

        // Eliminar la última devuelve el fin anterior y la cuenta baja.
        var ultima = (await obras.ObtenerDetalleAsync(obraId))!.Prorrogas.MaxBy(p => p.Numero)!;
        Assert.True(await obras.EliminarProrrogaAsync(ultima.Id, ultima.RowVersion));
        var sinUltima = await servicio.BuildVmAsync(obraId);
        Assert.Equal(new DateTime(2031, 3, 31), sinUltima.FechaFin);
        Assert.Equal(1, sinUltima.CantidadProrrogas);
    }

    [Fact]
    public async Task AgregarAutorizante_BasicaUnicaYAdicionalesAutonumeran()
    {
        var obraId = await CrearObraAsync();
        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);

        await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);
        var ad1 = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Adicional, null, "Refuerzo");
        var ad2 = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Adicional, null, null);

        Assert.Equal(1, ad1.Numero);
        Assert.Equal(2, ad2.Numero);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null));
        Assert.Contains("ya existe", ex.Message);
    }

    [Fact]
    public async Task MarcarCargada_SinBloques_Rechaza()
    {
        var obraId = await CrearObraAsync();
        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.MarcarCargadaAsync(plan.Id));
        Assert.Contains("no tiene bloques", ex.Message);
    }

    [Fact]
    public async Task BuildVm_BucketAnualHuerfano_VuelveEditableYSePuedeVaciar()
    {
        // Obra 01/2030..12/2030: la grilla mensualiza 2030 y agrega buckets 2031/2032.
        int obraId;
        await using (var db = fx.CrearContexto())
        {
            var obra = new Obra
            {
                Nombre = $"Obra plan {Guid.NewGuid():N}", NumeroLicitacion = "LP PLAN",
                FechaActaInicio = new DateTime(2030, 1, 1), FechaFinalContrato = new DateTime(2030, 12, 1)
            };
            db.Obras.Add(obra);
            await db.SaveChangesAsync();
            obraId = obra.Id;
        }
        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);
        var basica = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);

        var vm0 = await servicio.BuildVmAsync(obraId);
        await servicio.GuardarGrillaAsync(plan.Id,
        [
            new(basica.Id, ConceptoPlanMonto.MontoAutorizado, null, null, Moneda.Pesos, 100m),
            new(basica.Id, ConceptoPlanMonto.CalculoAnual, 2031, null, Moneda.Pesos, 100m),
        ], vm0.Periodos, vm0.RowVersion);

        // Ampliación de plazo: 2031 pasa a renderizarse mensual (hasta jun/2031) y el
        // CalculoAnual 2031 guardado queda sin bucket propio en la cola normal.
        await using (var db = fx.CrearContexto())
        {
            (await db.Obras.SingleAsync(o => o.Id == obraId)).FechaFinalContrato = new DateTime(2031, 6, 1);
            await db.SaveChangesAsync();
        }

        var vm = await servicio.BuildVmAsync(obraId);

        // El bucket huérfano se renderiza editable junto a los meses de 2031, con la
        // cola anual ordenada por año, y deja de figurar como "fuera de horizonte".
        Assert.Contains(vm.Periodos, p => p.EsAnual && p.Anio == 2031);
        Assert.Contains(vm.Periodos, p => !p.EsAnual && p.Anio == 2031 && p.Mes == 6);
        var anuales = vm.Periodos.Where(p => p.EsAnual).Select(p => p.Anio).ToList();
        Assert.Equal(anuales.OrderBy(a => a).ToList(), anuales);
        var render = vm.Periodos
            .Select(p => (p.EsAnual ? ConceptoPlanMonto.CalculoAnual : ConceptoPlanMonto.Mensual, (int?)p.Anio, p.Mes))
            .ToHashSet();
        Assert.Empty(vm.Bloques.Single().DetalleFueraDeHorizonte(render));

        // Redistribuir: el monto pasa a jun/2031 y el bucket (no enviado) se elimina.
        await servicio.GuardarGrillaAsync(plan.Id,
        [
            new(basica.Id, ConceptoPlanMonto.MontoAutorizado, null, null, Moneda.Pesos, 100m),
            new(basica.Id, ConceptoPlanMonto.Mensual, 2031, 6, Moneda.Pesos, 100m),
        ], vm.Periodos, vm.RowVersion);

        var final = await servicio.BuildVmAsync(obraId);
        Assert.DoesNotContain(final.Periodos, p => p.EsAnual && p.Anio == 2031);
        Assert.Equal(100m, final.Bloques.Single().Valor(ConceptoPlanMonto.Mensual, 2031, 6, Moneda.Pesos));
    }

    [Fact]
    public async Task EnviarARevision_ConMotivoSoloEspacios_Rechaza()
    {
        var (servicio, _) = Crear(Roles.Admin);
        var (_, plan, _) = await CrearPlanBalanceadoAsync(servicio);
        await servicio.MarcarCargadaAsync(plan.Id);

        // El RequiredValidator del form deja pasar espacios; sin el espejo server el
        // plan quedaba EnRevision con la alerta oculta y el mail al director en blanco.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servicio.EnviarARevisionAsync(plan.Id, "   ", null));
        Assert.Contains("motivo", ex.Message);

        await using var db = fx.CrearContexto();
        Assert.Equal(EstadoPlanificacion.Cargada, (await db.Planificaciones.SingleAsync(p => p.Id == plan.Id)).Estado);
    }

    [Fact]
    public async Task CircuitoCompleto_CargadaRevisionCargadaAprobada_ConMails()
    {
        var (servicio, mails) = Crear(Roles.Admin);
        var (_, plan, _) = await CrearPlanBalanceadoAsync(servicio);

        await servicio.MarcarCargadaAsync(plan.Id);                       // → Gerente
        await servicio.EnviarARevisionAsync(plan.Id, "Faltan meses", null); // → Director
        await servicio.MarcarCargadaAsync(plan.Id);                       // → Gerente
        await servicio.AprobarAsync(plan.Id);                             // → Presupuesto

        await using var db = fx.CrearContexto();
        var final = await db.Planificaciones.SingleAsync(p => p.Id == plan.Id);
        Assert.Equal(EstadoPlanificacion.Aprobada, final.Estado);
        Assert.NotNull(final.FechaAprobacion);
        Assert.Null(final.MotivoRevision); // la re-carga limpió el motivo

        Assert.Equal(4, mails.Enviados.Count);
        Assert.Contains("director@test.local", mails.Enviados[1].Destinatarios);
        Assert.Contains("presupuesto@test.local", mails.Enviados[3].Destinatarios);

        // El mail de aprobación pide la acción que le toca a Presupuesto: tomar
        // conocimiento (es lo que registra la versión del mes), no es informativo.
        Assert.Contains("<p>Ingresá al sistema para tomar conocimiento de la planificación de la obra.</p>", mails.Enviados[3].Cuerpo);
        Assert.DoesNotContain("no requiere ninguna acción", mails.Enviados[3].Cuerpo);
    }

    [Fact]
    public async Task MailDeTransicion_NombraAlUsuarioPorElNombreCargadoEnUsuarios()
    {
        // Antes decía «DOMINIO\usuario marcó como Cargada…».
        var cuenta = $@"TEST\u{Guid.NewGuid():N}";
        await using (var db = fx.CrearContexto())
        {
            db.Usuarios.Add(new Usuario { WindowsUser = cuenta, Nombre = " Ana <Prueba> ", Activo = true });
            await db.SaveChangesAsync();
        }
        var (servicio, mails) = CrearComo(cuenta, Roles.Admin);
        var (_, plan, _) = await CrearPlanBalanceadoAsync(servicio);

        await servicio.MarcarCargadaAsync(plan.Id);
        await servicio.AprobarAsync(plan.Id);

        Assert.Equal(2, mails.Enviados.Count);
        Assert.All(mails.Enviados, m =>
        {
            Assert.Contains("Ana &lt;Prueba&gt;", m.Cuerpo);
            Assert.DoesNotContain(cuenta, m.Cuerpo);
            AssertParrafosSinAnidar(m.Cuerpo);
        });
    }

    [Fact]
    public async Task MailDeCargada_CuentaNoRegistrada_UsaLaCuentaWindows()
    {
        var cuenta = $@"TEST\u{Guid.NewGuid():N}";
        var (servicio, mails) = CrearComo(cuenta, Roles.Admin);
        var (obraId, plan, _) = await CrearPlanBalanceadoAsync(servicio);
        string obra;
        await using (var db = fx.CrearContexto())
            obra = await db.Obras.Where(o => o.Id == obraId).Select(o => o.Nombre + " (" + o.NumeroLicitacion + ")").SingleAsync();

        await servicio.MarcarCargadaAsync(plan.Id);

        Assert.StartsWith($"<p>Se ha registrado la carga de la planificación de la obra <b>{obra}</b>, realizada por {cuenta}.</p>" +
                          "<p>Ingresá al sistema para revisar la planificación y aprobarla o enviarla a revisión.</p>",
            Assert.Single(mails.Enviados).Cuerpo);
    }

    [Fact]
    public async Task MailDeRevision_MotivoYCorreccionesEnParrafosPropios_ConLosSaltosDeLinea()
    {
        var (servicio, mails) = Crear(Roles.Admin);
        var (obraId, plan, _) = await CrearPlanBalanceadoAsync(servicio);
        await servicio.MarcarCargadaAsync(plan.Id);

        await servicio.EnviarARevisionAsync(plan.Id, "Faltan meses", "1. Mover <enero>\r\n2. Revisar febrero");

        var (destinatarios, _, cuerpo) = mails.Enviados[1];
        Assert.Contains("director@test.local", destinatarios);
        // Antes iban adentro del párrafo del mensaje (<p> anidados) y en un solo renglón.
        Assert.Contains("</p><p><b>Motivo:</b> Faltan meses</p>" +
                        "<p><b>Correcciones:</b> 1. Mover &lt;enero&gt;<br>2. Revisar febrero</p>" +
                        "<p>Realizá las correcciones correspondientes y volvé a marcar la planificación como Cargada.</p>", cuerpo);
        Assert.Contains($"<a href=\"http://test/planificacion/{obraId}/editar\">Abrir la planificación</a>", cuerpo);
        AssertParrafosSinAnidar(cuerpo);
    }

    /// <summary>
    /// Los &lt;p&gt; del cuerpo abren y cierran sin anidarse: un &lt;p&gt; adentro de otro
    /// es HTML inválido y el cliente de correo deja un párrafo vacío de más.
    /// </summary>
    private static void AssertParrafosSinAnidar(string html)
    {
        var abiertos = 0;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(html, @"</?p\b[^>]*>"))
        {
            abiertos += m.Value.StartsWith("</") ? -1 : 1;
            Assert.InRange(abiertos, 0, 1);
        }
        Assert.Equal(0, abiertos);
    }

    [Fact]
    public async Task Aprobar_DesdePendiente_Rechaza()
    {
        var obraId = await CrearObraAsync();
        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.AprobarAsync(plan.Id));
        Assert.Contains("Cargado", ex.Message);
    }

    [Fact]
    public async Task MailCaido_NoRevierteLaTransicion()
    {
        var (servicio, mails) = Crear(Roles.Admin);
        var (_, plan, _) = await CrearPlanBalanceadoAsync(servicio);

        mails.Fallar = true;
        await servicio.MarcarCargadaAsync(plan.Id); // no debe lanzar: mail best-effort post-commit

        await using var db = fx.CrearContexto();
        Assert.Equal(EstadoPlanificacion.Cargada,
            (await db.Planificaciones.SingleAsync(p => p.Id == plan.Id)).Estado);
    }

    [Fact]
    public async Task EliminarUltimoBloque_VuelveAPendienteYLimpiaElRastro()
    {
        var (servicio, _) = Crear(Roles.Admin);
        var (_, plan, basica) = await CrearPlanBalanceadoAsync(servicio);
        await servicio.MarcarCargadaAsync(plan.Id);

        // Cargada es de solo lectura: ni siquiera se quitan bloques. Vuelve por revisión.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.EliminarAutorizanteAsync(basica.Id));
        Assert.Contains("no se puede modificar", ex.Message);
        await servicio.EnviarARevisionAsync(plan.Id, "rehacer", null);

        await servicio.EliminarAutorizanteAsync(basica.Id);

        await using var db = fx.CrearContexto();
        var final = await db.Planificaciones.Include(p => p.Autorizantes).SingleAsync(p => p.Id == plan.Id);
        Assert.Empty(final.Autorizantes);
        Assert.Equal(EstadoPlanificacion.Pendiente, final.Estado);
        Assert.Null(final.FechaCarga);
    }

    [Fact]
    public async Task GuardarGrilla_PreservaMontosFueraDelHorizonteEditado()
    {
        var obraId = await CrearObraAsync();
        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);
        var basica = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);

        // Mes dentro y mes fuera del horizonte que la grilla va a editar.
        await servicio.GuardarGrillaAsync(plan.Id,
            [new PlanMontoInput(basica.Id, ConceptoPlanMonto.Mensual, 2030, 1, Moneda.Pesos, 100m),
             new PlanMontoInput(basica.Id, ConceptoPlanMonto.Mensual, 2035, 6, Moneda.Pesos, 999m)],
            [new PeriodoVM(2030, 1), new PeriodoVM(2035, 6)]);

        // Nuevo guardado que solo edita 2030: borra y reescribe ese mes, pero el
        // monto de 2035 (fuera del horizonte renderizado) debe sobrevivir.
        await servicio.GuardarGrillaAsync(plan.Id,
            [new PlanMontoInput(basica.Id, ConceptoPlanMonto.Mensual, 2030, 1, Moneda.Pesos, 200m)],
            PeriodosTest);

        await using var db = fx.CrearContexto();
        var montos = await db.PlanMontos.Where(m => m.AutorizanteId == basica.Id)
            .OrderBy(m => m.Anio).ToListAsync();
        Assert.Equal(2, montos.Count);
        Assert.Equal(200m, montos[0].Monto);  // reescrito
        Assert.Equal(999m, montos[1].Monto);  // preservado
    }

    // ── Cambio de plazo con meses planificados ───────────────────────────────

    /// <summary>
    /// Obra 01/2030..06/2030 prorrogada a 03/2031, con la básica (100) repartida en 06/2030
    /// (40) y 02/2031 (60): eliminar o adelantar la prórroga deja afuera feb/2031.
    /// </summary>
    private async Task<(int ObraId, int PlanId, int BasicaId, ObraService Obras, PlanificacionService Servicio)> CrearPlanProrrogadoAsync()
    {
        int obraId;
        await using (var db = fx.CrearContexto())
        {
            var obra = new Obra
            {
                Nombre = $"Obra plan {Guid.NewGuid():N}", NumeroLicitacion = $"LP {Guid.NewGuid():N}", PresupuestoOficial = 100m,
                FechaActaInicio = new DateTime(2030, 1, 15), FechaFinalContrato = new DateTime(2030, 6, 30)
            };
            db.Obras.Add(obra);
            await db.SaveChangesAsync();
            obraId = obra.Id;
        }
        var obras = new ObraService(new TestDbFactory(fx.Options), new FakeCurrentUser(Roles.Admin));
        await obras.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2031, 3, 31) });

        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);
        var basica = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);
        var vm = await servicio.BuildVmAsync(obraId);
        var avisos = await servicio.GuardarGrillaAsync(plan.Id,
            [new(basica.Id, ConceptoPlanMonto.Mensual, 2030, 6, Moneda.Pesos, 40m),
             new(basica.Id, ConceptoPlanMonto.Mensual, 2031, 2, Moneda.Pesos, 60m)], vm.Periodos, vm.RowVersion);
        Assert.Empty(avisos); // con la prórroga, todo dentro del plazo
        return (obraId, plan.Id, basica.Id, obras, servicio);
    }

    private static async Task EliminarProrrogaAsync(ObraService obras, int obraId)
    {
        var p = (await obras.ObtenerDetalleAsync(obraId))!.Prorrogas.Single();
        Assert.True(await obras.EliminarProrrogaAsync(p.Id, p.RowVersion));
    }

    [Fact]
    public async Task PlazoAcortado_LosMesesDeAfueraSonEditables_YHayQueRedistribuirlosParaCargar()
    {
        var (obraId, planId, basicaId, obras, servicio) = await CrearPlanProrrogadoAsync();
        await EliminarProrrogaAsync(obras, obraId);

        // feb/2031 sigue en la grilla, marcado, después de los meses del plazo y antes de la
        // cola anual; ene y mar/2031 (sin montos) no.
        var vm = await servicio.BuildVmAsync(obraId);
        var fuera = new PeriodoVM(2031, 2);
        Assert.Equal(fuera, vm.Periodos.Last(p => !p.EsAnual));
        Assert.Equal(fuera, Assert.Single(vm.Periodos, vm.EsFueraDePlazo));
        Assert.Equal([2031, 2032], vm.Periodos.SkipWhile(p => !p.EsAnual).Select(p => p.Anio));
        Assert.Equal(60m, vm.Bloques.Single().Valor(ConceptoPlanMonto.Mensual, 2031, 2, Moneda.Pesos));

        // Aunque cuadra con el presupuesto, no pasa a Cargada.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.MarcarCargadaAsync(planId));
        Assert.Contains("fuera del plazo de la obra", ex.Message);
        Assert.Contains("Obra Básica: 02/2031", ex.Message);

        // Redistribuido desde la grilla: la fila desaparece y el plan avanza.
        Assert.Empty(await servicio.GuardarGrillaAsync(planId,
            [new(basicaId, ConceptoPlanMonto.Mensual, 2030, 6, Moneda.Pesos, 100m)], vm.Periodos, vm.RowVersion));
        Assert.DoesNotContain(fuera, (await servicio.BuildVmAsync(obraId)).Periodos);
        await servicio.MarcarCargadaAsync(planId);
    }

    [Fact]
    public async Task PlazoAcortado_ConElPlanCargadoOAprobado_NoAvanza()
    {
        var (obraId, planId, _, obras, servicio) = await CrearPlanProrrogadoAsync();
        await servicio.MarcarCargadaAsync(planId);
        await EliminarProrrogaAsync(obras, obraId);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.AprobarAsync(planId));
        Assert.Contains("fuera del plazo de la obra", ex.Message);

        // Con el plazo de vuelta se aprueba; si se acorta después, no se toma conocimiento.
        await obras.AgregarProrrogaAsync(new NuevaProrrogaVM { ObraId = obraId, FechaFinNueva = new DateTime(2031, 3, 31) });
        await servicio.AprobarAsync(planId);
        await EliminarProrrogaAsync(obras, obraId);
        ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.TomarConocimientoAsync(planId));
        Assert.Contains("fuera del plazo de la obra", ex.Message);
        // La salida: el Gerente lo devuelve a revisión.
        await servicio.EnviarARevisionAsync(planId, "Se acortó el plazo", null);
    }

    [Fact]
    public async Task AvisoDeCambioDePlazo_SoloPorLosMesesQueSacaElCambio()
    {
        var (obraId, _, _, obras, _) = await CrearPlanProrrogadoAsync();

        // Nuevo fin: feb/2031 adentro no avisa; afuera sí, con el importe.
        Assert.Null(await obras.AvisoNuevoFinAsync(obraId, new DateTime(2031, 2, 1)));
        Assert.Contains("02/2031 ($ 60,00)", await obras.AvisoNuevoFinAsync(obraId, new DateTime(2031, 1, 31)));

        // Ficha: con prórrogas manda el fin de la base; correr el inicio también saca meses.
        var ficha = (await obras.ObtenerAsync(obraId))!;
        ficha.FechaFinalContrato = new DateTime(2030, 6, 30);
        Assert.Null(await obras.AvisoCambioDePlazoAsync(ficha));
        ficha.FechaActaInicio = new DateTime(2030, 7, 1);
        var aviso = await obras.AvisoCambioDePlazoAsync(ficha);
        Assert.Contains("06/2030 ($ 40,00)", aviso);
        Assert.DoesNotContain("02/2031", aviso);

        // Ya acortado: lo que estaba afuera no se vuelve a avisar.
        await EliminarProrrogaAsync(obras, obraId);
        ficha = (await obras.ObtenerAsync(obraId))!;
        ficha.FechaFinalContrato = new DateTime(2030, 6, 15);
        Assert.Null(await obras.AvisoCambioDePlazoAsync(ficha));
        ficha.FechaFinalContrato = new DateTime(2030, 5, 31);
        aviso = await obras.AvisoCambioDePlazoAsync(ficha);
        Assert.Contains("06/2030", aviso);
        Assert.DoesNotContain("02/2031", aviso);

        // Un Director sin la obra asignada no ve sus montos.
        var ajeno = new ObraService(new TestDbFactory(fx.Options), new FakeCurrentUser(Roles.Director));
        Assert.Null(await ajeno.AvisoNuevoFinAsync(obraId, new DateTime(2030, 5, 31)));
    }

    [Fact]
    public async Task GuardarGrilla_SinBloques_Rechaza()
    {
        var obraId = await CrearObraAsync();
        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servicio.GuardarGrillaAsync(plan.Id, [], PeriodosTest));
        Assert.Contains("no tiene bloques", ex.Message);
    }

    [Fact]
    public async Task BedDeEconomia_ConAutorizadoYMesesEnNegativo_CuadraYAvanza()
    {
        var (servicio, _) = Crear(Roles.Admin);
        var (obraId, plan, basica) = await CrearPlanBalanceadoAsync(servicio);
        var bed = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.BED, null, null);
        PlanMontoInput Mes(int autId, int mes, decimal monto) =>
            new(autId, ConceptoPlanMonto.Mensual, 2030, mes, Moneda.Pesos, monto);
        PlanMontoInput[] comunes =
        [
            Mes(basica.Id, 1, 100m),
            new(bed.Id, ConceptoPlanMonto.MontoAutorizado, null, null, Moneda.Pesos, -40m),
            Mes(bed.Id, 1, -10m)
        ];

        // A medio cargar: falta planificar (en negativo), no "de más".
        var avisos = await servicio.GuardarGrillaAsync(plan.Id, comunes, PeriodosTest);
        Assert.Single(avisos, a => a.Contains($"falta planificar {-30m:N2}"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.MarcarCargadaAsync(plan.Id));
        Assert.Contains($"falta planificar {-30m:N2}", ex.Message);

        // Completa: los negativos se guardan tal cual y el plan avanza.
        avisos = await servicio.GuardarGrillaAsync(plan.Id, [.. comunes, Mes(bed.Id, 2, -30m)], PeriodosTest);
        Assert.DoesNotContain(avisos, a => a.Contains("Autorizado vs Planificado"));
        var bloque = (await servicio.BuildVmAsync(obraId)).Bloques.Single(b => b.AutorizanteId == bed.Id);
        Assert.Equal(-40m, bloque.Valor(ConceptoPlanMonto.MontoAutorizado, null, null, Moneda.Pesos));
        Assert.Equal(-30m, bloque.Valor(ConceptoPlanMonto.Mensual, 2030, 2, Moneda.Pesos));

        await servicio.MarcarCargadaAsync(plan.Id);
        Assert.Equal(EstadoPlanificacion.Cargada, (await servicio.BuildVmAsync(obraId)).Estado);
    }

    [Fact]
    public async Task GuardarGrilla_Desbalanceada_SeGuardaPeroNoPasaACargada()
    {
        var obraId = await CrearObraAsync(presupuestoOficial: 1000m);
        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);
        var basica = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);

        // El guardado no exige el balance: queda registrado tal cual y devuelve el aviso
        // (la misma regla que después exige el cambio de paso).
        var avisos = await servicio.GuardarGrillaAsync(plan.Id,
            [new PlanMontoInput(basica.Id, ConceptoPlanMonto.Mensual, 2030, 1, Moneda.Pesos, 300m)],
            PeriodosTest);
        Assert.Single(avisos, a => a.Contains("Autorizado vs Planificado") && a.Contains("falta planificar 700"));
        await using (var db = fx.CrearContexto())
            Assert.Equal(1, await db.PlanMontos.CountAsync(m => m.AutorizanteId == basica.Id));

        // El cambio de paso es el que lo exige: sigue Pendiente.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.MarcarCargadaAsync(plan.Id));
        Assert.Contains("Autorizado vs Planificado", ex.Message);
        Assert.Contains("falta planificar 700", ex.Message);
        Assert.Equal(EstadoPlanificacion.Pendiente, (await servicio.BuildVmAsync(obraId)).Estado);
    }

    [Fact]
    public async Task Aprobar_Desbalanceado_Rechaza()
    {
        var (servicio, _) = Crear(Roles.Admin);
        var (_, plan, basica) = await CrearPlanBalanceadoAsync(servicio);
        await servicio.MarcarCargadaAsync(plan.Id);

        // Se desbalancea después de Cargada (por fuera del guardado): Aprobar lo frena.
        await using (var db = fx.CrearContexto())
        {
            db.PlanMontos.Add(new PlanMonto
            {
                AutorizanteId = basica.Id, Concepto = ConceptoPlanMonto.Mensual,
                Anio = 2030, Mes = 2, Moneda = Moneda.Pesos, Monto = 50m
            });
            await db.SaveChangesAsync();
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.AprobarAsync(plan.Id));
        Assert.Contains("Autorizado vs Planificado", ex.Message);
    }

    [Fact]
    public async Task GuardarGrilla_ConTokenDeSesionViejo_DaConflicto()
    {
        var obraId = await CrearObraAsync();
        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);
        var basica = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);
        // El token de la página ya con el bloque: agregarlo también renueva el rowversion.
        var tokenViejo = (await servicio.BuildVmAsync(obraId)).RowVersion;

        // Otro guardado en el medio bumpea el rowversion del plan.
        await servicio.GuardarGrillaAsync(plan.Id,
            [new PlanMontoInput(basica.Id, ConceptoPlanMonto.MontoAutorizado, null, null, Moneda.Pesos, 100m),
             new PlanMontoInput(basica.Id, ConceptoPlanMonto.Mensual, 2030, 1, Moneda.Pesos, 100m)],
            PeriodosTest);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            servicio.GuardarGrillaAsync(plan.Id,
                [new PlanMontoInput(basica.Id, ConceptoPlanMonto.MontoAutorizado, null, null, Moneda.Pesos, 50m),
                 new PlanMontoInput(basica.Id, ConceptoPlanMonto.Mensual, 2030, 1, Moneda.Pesos, 50m)],
                PeriodosTest, tokenViejo));
    }

    [Fact]
    public async Task DirectorPuro_SoloOperaSusObrasAsignadas()
    {
        var (admin, _) = Crear(Roles.Admin);
        var (obraId, plan, _) = await CrearPlanBalanceadoAsync(admin);

        // Director sin la obra asignada: rechazo aunque tenga el rol de carga.
        var (director, _) = Crear(Roles.Director);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => director.MarcarCargadaAsync(plan.Id));
        Assert.Contains("no está asignada", ex.Message);

        // Se le asigna la obra (mismo WindowsUser que FakeCurrentUser) → puede.
        await using (var db = fx.CrearContexto())
        {
            var usuario = new Usuario { WindowsUser = @"TEST\tester", Nombre = "Tester", Activo = true };
            db.Usuarios.Add(usuario);
            await db.SaveChangesAsync();
            var obra = await db.Obras.SingleAsync(o => o.Id == obraId);
            obra.DirectorUsuarioId = usuario.Id;
            await db.SaveChangesAsync();
        }
        await director.MarcarCargadaAsync(plan.Id);

        await using var db2 = fx.CrearContexto();
        Assert.Equal(EstadoPlanificacion.Cargada,
            (await db2.Planificaciones.SingleAsync(p => p.Id == plan.Id)).Estado);
    }

    [Fact]
    public async Task RolSinPermisoDeEdicion_Rechaza()
    {
        var obraId = await CrearObraAsync();
        var (admin, _) = Crear(Roles.Admin);
        var plan = await admin.GetOrCreateAsync(obraId);

        var (presupuesto, _) = Crear(Roles.Presupuesto); // solo lectura en el circuito
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            presupuesto.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null));
        Assert.Contains("permiso", ex.Message);

        // El gerente aprueba o envía a revisión, pero no edita la grilla.
        var basica = await admin.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);
        var (gerente, _) = Crear(Roles.Gerente);
        var exGrilla = await Assert.ThrowsAsync<InvalidOperationException>(() => gerente.GuardarGrillaAsync(plan.Id,
            [new PlanMontoInput(basica.Id, ConceptoPlanMonto.MontoAutorizado, null, null, Moneda.Pesos, 100m)],
            PeriodosTest));
        Assert.Contains("permiso", exGrilla.Message);
        var exBloque = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gerente.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Adicional, null, "Extra"));
        Assert.Contains("permiso", exBloque.Message);
    }

    // ── Mes del anticipo ≤ mes de inicio de la obra (acta o contrato) ─────────

    [Fact]
    public async Task AnticipoPosteriorAlInicio_SeGuardaPeroNoPasaACargada()
    {
        int obraId;
        await using (var db = fx.CrearContexto())
        {
            var obra = new Obra
            {
                Nombre = $"Obra plan {Guid.NewGuid():N}", NumeroLicitacion = "LP PLAN",
                FechaActaInicio = new DateTime(2030, 3, 15), FechaFinalContrato = new DateTime(2030, 12, 1),
                PresupuestoOficial = 1000m
            };
            db.Obras.Add(obra);
            await db.SaveChangesAsync();
            obraId = obra.Id;
        }
        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);
        var basica = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);
        var vm = await servicio.BuildVmAsync(obraId);

        // Anticipo en abr/2030, un mes después del acta (mar/2030): la grilla lo guarda
        // igual (la página solo avisa)...
        await servicio.GuardarGrillaAsync(plan.Id,
            [new(basica.Id, ConceptoPlanMonto.AnticipoFinanciero, 2030, 4, Moneda.Pesos, 200m),
             new(basica.Id, ConceptoPlanMonto.Mensual, 2030, 3, Moneda.Pesos, 800m)],
            vm.Periodos, vm.RowVersion);
        var tardio = await servicio.BuildVmAsync(obraId);
        Assert.Equal(new PeriodoVM(2030, 4), tardio.Bloques.Single().MesAnticipo());

        // ...pero el cambio de paso a Cargada lo rechaza y el plan sigue Pendiente.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.MarcarCargadaAsync(plan.Id));
        Assert.Contains("mes del acta de inicio (03/2030)", ex.Message);
        Assert.Contains("Obra Básica: 04/2030", ex.Message);
        Assert.Equal(EstadoPlanificacion.Pendiente, (await servicio.BuildVmAsync(obraId)).Estado);

        // Corregido a feb/2030 (antes del inicio): guarda y pasa a Cargada.
        await servicio.GuardarGrillaAsync(plan.Id,
            [new(basica.Id, ConceptoPlanMonto.AnticipoFinanciero, 2030, 2, Moneda.Pesos, 200m),
             new(basica.Id, ConceptoPlanMonto.Mensual, 2030, 3, Moneda.Pesos, 800m)],
            tardio.Periodos, tardio.RowVersion);
        await servicio.MarcarCargadaAsync(plan.Id);

        var cargado = await servicio.BuildVmAsync(obraId);
        Assert.Equal(new PeriodoVM(2030, 2), cargado.Bloques.Single().MesAnticipo());
        Assert.Equal(EstadoPlanificacion.Cargada, cargado.Estado);
    }

    // ── La Obra Básica se controla contra el presupuesto de la obra ───────────

    [Fact]
    public async Task Basica_BalanceaContraElAdjudicadoOSiNoElOficial_IgnorandoFilasViejas()
    {
        // Oficial 1000 (+ US$ 50), adjudicado 800 solo en pesos: manda el adjudicado en
        // todas las monedas (el US$ oficial no aplica: la referencia en USD es 0).
        int obraId;
        await using (var db = fx.CrearContexto())
        {
            var obra = new Obra
            {
                Nombre = $"Obra plan {Guid.NewGuid():N}", NumeroLicitacion = "LP PLAN",
                PresupuestoOficial = 1000m, PresupuestoOficialUSD = 50m, PresupuestoAdjudicado = 800m,
                FechaFinalContrato = new DateTime(2030, 12, 1)
            };
            db.Obras.Add(obra);
            await db.SaveChangesAsync();
            obraId = obra.Id;
        }
        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);
        var basica = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);

        // Una celda de Monto Autorizado para la básica (la grilla ya no la manda) se
        // descarta; y una fila vieja persistida antes de la regla se ignora en el balance.
        await servicio.GuardarGrillaAsync(plan.Id,
            [new PlanMontoInput(basica.Id, ConceptoPlanMonto.MontoAutorizado, null, null, Moneda.Pesos, 5000m),
             new PlanMontoInput(basica.Id, ConceptoPlanMonto.Mensual, 2030, 1, Moneda.Pesos, 800m)],
            PeriodosTest);
        await using (var db = fx.CrearContexto())
        {
            Assert.Equal(1, await db.PlanMontos.CountAsync(m => m.AutorizanteId == basica.Id));
            db.PlanMontos.Add(new PlanMonto
            {
                AutorizanteId = basica.Id, Concepto = ConceptoPlanMonto.MontoAutorizado,
                Moneda = Moneda.Pesos, Monto = 5000m
            });
            await db.SaveChangesAsync();
        }

        var vm = await servicio.BuildVmAsync(obraId);
        Assert.Equal(800m, vm.PresupuestoReferencia(Moneda.Pesos));
        Assert.Equal(0m, vm.PresupuestoReferencia(Moneda.USD));
        Assert.Equal("Presupuesto adjudicado", vm.PresupuestoEtiqueta);
        Assert.Equal(800m, vm.Bloques.Single().Valor(ConceptoPlanMonto.MontoAutorizado, null, null, Moneda.Pesos));
        Assert.Equal(0m, vm.Bloques.Single().Valor(ConceptoPlanMonto.MontoAutorizado, null, null, Moneda.USD));

        await servicio.MarcarCargadaAsync(plan.Id); // balancea: 800 planificados contra 800 adjudicados
        await servicio.AprobarAsync(plan.Id);
        await servicio.TomarConocimientoAsync(plan.Id);

        await using var db2 = fx.CrearContexto();
        var snap = await db2.PlanificacionSnapshots.Include(s => s.Montos).SingleAsync(s => s.ObraId == obraId);
        Assert.Single(snap.Montos, m => m.Concepto == ConceptoPlanMonto.MontoAutorizado && m.Monto == 800m);
        Assert.DoesNotContain(snap.Montos, m => m.Monto == 5000m);

        // Sin adjudicado, manda el oficial: la curva de 800 ya no balancea contra 1000.
        await servicio.EnviarARevisionAsync(plan.Id, "se anuló la adjudicación", null);
        await using (var db = fx.CrearContexto())
        {
            (await db.Obras.SingleAsync(o => o.Id == obraId)).PresupuestoAdjudicado = null;
            await db.SaveChangesAsync();
        }
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.MarcarCargadaAsync(plan.Id));
        Assert.Contains("falta planificar 200", ex.Message);
    }

    [Fact]
    public async Task ObraSoloEnDolares_PlanificaContraElOficialEnDolares()
    {
        // Camino real de la ficha: alta por ObraService con el oficial solo en US$ (pesos
        // vacío → 0 en la entidad) y después el plan de esa obra.
        var obras = new ObraService(new TestDbFactory(fx.Options), new FakeCurrentUser(Roles.Admin));
        var nombre = $"Obra USD {Guid.NewGuid():N}";
        await obras.CrearAsync(new ObraVM
        {
            Nombre = nombre, NumeroLicitacion = "LP USD",
            PresupuestoOficial = null, PresupuestoOficialUSD = 500m,
            FechaFinalContrato = new DateTime(2030, 12, 1)
        });
        int obraId;
        await using (var db = fx.CrearContexto())
            obraId = (await db.Obras.SingleAsync(o => o.Nombre == nombre)).Id;

        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);
        var basica = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);

        var vm = await servicio.BuildVmAsync(obraId);
        Assert.Equal("Presupuesto oficial", vm.PresupuestoEtiqueta);
        Assert.Equal(500m, vm.PresupuestoReferencia(Moneda.USD));
        Assert.Equal(0m, vm.PresupuestoReferencia(Moneda.Pesos));
        Assert.True(vm.Presupuestos.TieneReferencia);
        Assert.Equal(500m, vm.Bloques.Single().Valor(ConceptoPlanMonto.MontoAutorizado, null, null, Moneda.USD));

        // Curva en dólares por el total: el circuito avanza.
        await servicio.GuardarGrillaAsync(plan.Id,
            [new PlanMontoInput(basica.Id, ConceptoPlanMonto.Mensual, 2030, 1, Moneda.USD, 500m)],
            PeriodosTest);
        await servicio.MarcarCargadaAsync(plan.Id);
    }

    [Fact]
    public async Task ObraSinPresupuesto_SeGuardaPeroNoPasaACargada()
    {
        var obraId = await CrearObraAsync(); // presupuesto 0: obra anterior a la columna
        var (servicio, _) = Crear(Roles.Admin);
        var plan = await servicio.GetOrCreateAsync(obraId);
        var basica = await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Basica, null, null);
        var avisos = await servicio.GuardarGrillaAsync(plan.Id,
            [new PlanMontoInput(basica.Id, ConceptoPlanMonto.Mensual, 2030, 1, Moneda.Pesos, 100m)],
            PeriodosTest);
        Assert.Contains(avisos, a => a.Contains("no tiene presupuesto oficial"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.MarcarCargadaAsync(plan.Id));
        Assert.Contains("no tiene presupuesto oficial", ex.Message);
    }

    [Fact]
    public async Task GrillaSoloEditableEnPendienteOEnRevision()
    {
        var (servicio, _) = Crear(Roles.Admin);
        var (_, plan, basica) = await CrearPlanBalanceadoAsync(servicio);
        var celda = new PlanMontoInput(basica.Id, ConceptoPlanMonto.Mensual, 2030, 1, Moneda.Pesos, 100m);

        // Cargada: ni montos ni bloques.
        await servicio.MarcarCargadaAsync(plan.Id);
        var exGuardar = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servicio.GuardarGrillaAsync(plan.Id, [celda], PeriodosTest));
        Assert.Contains("está Cargada", exGuardar.Message);
        var exBloque = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Adicional, null, "Extra"));
        Assert.Contains("no se puede modificar", exBloque.Message);

        // Aprobada: tampoco.
        await servicio.AprobarAsync(plan.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            servicio.GuardarGrillaAsync(plan.Id, [celda], PeriodosTest));

        // Vuelve a una instancia permitida (En revisión): se edita de nuevo.
        await servicio.EnviarARevisionAsync(plan.Id, "corregir", null);
        await servicio.GuardarGrillaAsync(plan.Id, [celda], PeriodosTest);
        await servicio.AgregarAutorizanteAsync(plan.Id, TipoAutorizante.Adicional, null, "Extra");
    }

    [Fact]
    public async Task TomarConocimiento_PlanAprobadoDesbalanceadoPorFuera_Rechaza()
    {
        // Backstop: datos desbalanceados por fuera del guardado (la grilla ya no se
        // edita en Aprobada) no pueden convertirse en la versión oficial del mes.
        var (servicio, _) = Crear(Roles.Admin);
        var (_, plan, basica) = await CrearPlanBalanceadoAsync(servicio);
        await servicio.MarcarCargadaAsync(plan.Id);
        await servicio.AprobarAsync(plan.Id);

        await using (var db = fx.CrearContexto())
        {
            db.PlanMontos.Add(new PlanMonto
            {
                AutorizanteId = basica.Id, Concepto = ConceptoPlanMonto.Mensual,
                Anio = 2030, Mes = 2, Moneda = Moneda.Pesos, Monto = 200m
            });
            await db.SaveChangesAsync();
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.TomarConocimientoAsync(plan.Id));
        Assert.Contains("Autorizado vs Planificado", ex.Message);
        await using var db2 = fx.CrearContexto();
        Assert.Null((await db2.Planificaciones.SingleAsync(p => p.Id == plan.Id)).FechaTomaConocimiento);
    }

    [Fact]
    public async Task CambioDePaso_ObraQuePasoAProyectada_Rechaza()
    {
        // Pestaña abierta antes de que la obra saliera de Planificación: el servicio
        // no deja avanzar el plan aunque la página no lo haya detectado.
        var (servicio, _) = Crear(Roles.Admin);
        var (obraId, plan, _) = await CrearPlanBalanceadoAsync(servicio);
        await using (var db = fx.CrearContexto())
        {
            (await db.Obras.SingleAsync(o => o.Id == obraId)).FechaFinalContrato = null;
            await db.SaveChangesAsync();
        }

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => servicio.MarcarCargadaAsync(plan.Id));
        Assert.Contains("Proyectada", ex.Message);
    }

    // ── Obras "Proyectadas" (sin plazo ni expediente) quedan fuera del módulo ──

    [Fact]
    public async Task Listado_ExcluyeObrasProyectadas()
    {
        var proyectadaId = await CrearObraAsync(proyectada: true);
        int vigenteId;
        await using (var db = fx.CrearContexto())
        {
            var obra = new Obra
            {
                Nombre = $"Obra plan {Guid.NewGuid():N}", NumeroLicitacion = "LP PLAN",
                FechaFinalContrato = DateTime.Today.AddYears(1)
            };
            db.Obras.Add(obra);
            await db.SaveChangesAsync();
            vigenteId = obra.Id;
        }
        var (servicio, _) = Crear(Roles.Admin);

        var listado = await servicio.ListadoAsync();

        Assert.Contains(listado.Obras, o => o.Id == vigenteId);
        Assert.DoesNotContain(listado.Obras, o => o.Id == proyectadaId);
    }

    [Fact]
    public async Task VerificarAcceso_ObraProyectada_LaRechaza()
    {
        var proyectadaId = await CrearObraAsync(proyectada: true);
        var (servicio, _) = Crear(Roles.Admin);

        Assert.Equal(AccesoPlanObra.Proyectada, await servicio.VerificarAccesoObraAsync(proyectadaId));
        Assert.Equal(AccesoPlanObra.NoEncontrada, await servicio.VerificarAccesoObraAsync(-1));
    }
}
