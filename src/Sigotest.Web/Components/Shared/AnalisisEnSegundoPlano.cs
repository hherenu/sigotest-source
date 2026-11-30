namespace SIGO.Components.Shared;

/// <summary>
/// Corre el análisis de una planilla fuera del circuito de Blazor y cancelable. Antes las
/// páginas de importación analizaban las hojas en el circuito: con un libro grande la
/// pantalla no respondía, y cerrar el diálogo o salir de la página no lo cortaba. Un
/// análisis nuevo cancela el anterior (se eligió otro archivo u otra hoja) y
/// <see cref="Dispose"/> cancela el que esté en curso.
/// </summary>
public sealed class AnalisisEnSegundoPlano : IDisposable
{
    private CancellationTokenSource? vigente;

    /// <summary>
    /// Vigente = false si el análisis se canceló o lo reemplazó otro mientras corría: la
    /// página descarta el resultado (otro análisis más nuevo ya es el que manda).
    /// </summary>
    public async Task<(bool Vigente, T? Resultado)> EjecutarAsync<T>(Func<CancellationToken, T> analizar)
    {
        Cancelar();
        var cts = new CancellationTokenSource();
        vigente = cts;
        try
        {
            var resultado = await Task.Run(() => analizar(cts.Token), cts.Token);
            return ReferenceEquals(vigente, cts) ? (true, resultado) : (false, default);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return (false, default);
        }
    }

    /// <summary>Descarta el análisis en curso (se quitó la planilla o llegó otra).</summary>
    public void Cancelar()
    {
        vigente?.Cancel();
        vigente = null;
    }

    public void Dispose() => Cancelar();
}
