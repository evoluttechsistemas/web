namespace EvolutCRM.Services;

/// <summary>
/// De hora em hora: põe o desconto das indicações "Confirmado" nas mensalidades em aberto que foram
/// geradas depois (à mão, com o valor cheio) e tira das indicações que deixaram de ser "Confirmado".
/// A tela de Indicações já ajusta na hora em que o status muda; isto aqui cobre o resto.
/// </summary>
public sealed class IndicacaoDescontoBackgroundService(IConfiguration configuration,
    ILogger<IndicacaoDescontoBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan Intervalo = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromMinutes(2), ct); }   // deixa o sistema subir
        catch (OperationCanceledException) { return; }

        var servico = new IndicacaoDescontoService(configuration);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var n = await servico.SincronizarTudoAsync(ct);
                if (n > 0) logger.LogInformation("Desconto de indicações ajustado em {Qtd} indicação(ões).", n);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogError(ex, "Falha ao conferir o desconto das indicações."); }

            try { await Task.Delay(Intervalo, ct); }
            catch (OperationCanceledException) { return; }
        }
    }
}
