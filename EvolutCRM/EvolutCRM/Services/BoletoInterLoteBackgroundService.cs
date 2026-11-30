namespace EvolutCRM.Services;

/// <summary>
/// Processa os lotes de boletos (BoletoInterLote.cs) e as cobranças automáticas (CobrancaLote.cs):
/// a cada 20 segundos olha se algum lote em andamento já pode ir para o próximo título
/// (1 por minuto, de segunda a sexta, das 08h às 18h).
/// </summary>
public sealed class BoletoInterLoteBackgroundService(IServiceScopeFactory scopes,
    ILogger<BoletoInterLoteBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan Intervalo = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(45), ct); }   // deixa o sistema subir
        catch (OperationCanceledException) { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (BoletoInterService.HorarioDoLote(DateTime.Now))
                {
                    using var scope = scopes.CreateScope();
                    var boletos = scope.ServiceProvider.GetRequiredService<BoletoInterService>();
                    await boletos.ProcessarLotesAsync(ct);
                    // Cobrança automática (CobrancaLote.cs): mesma regra de horário e de 1 por minuto
                    try { await boletos.ProcessarCobrancasAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) { logger.LogError(ex, "Falha no processamento da cobrança automática."); }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "Falha no processamento dos lotes de boletos."); }

            try { await Task.Delay(Intervalo, ct); }
            catch (OperationCanceledException) { return; }
        }
    }
}
