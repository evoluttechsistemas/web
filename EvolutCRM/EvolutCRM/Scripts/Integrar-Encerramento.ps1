# O sincronizador contém configuração privada e fica fora do Git.
# Integra apenas a rotina de encerramento ao sincronizador local.
$arquivo = Join-Path $PSScriptRoot '..\APIEvolutTech\Services\EnvioWhatsAppBackgroundService.cs'
$s = Get-Content -LiteralPath $arquivo -Raw -Encoding UTF8
if ($s.Contains('EncerramentoWhatsApp.ProcessarAsync')) { return }
$i = $s.IndexOf('        private const int PESQUISA_JANELA_MINUTOS')
$j = $s.IndexOf('        private void LogDb(', $i)
if ($i -lt 0 -or $j -le $i -or !$s.Substring($i,$j-$i).Contains('private async Task ProcessarPesquisaSatisfacaoAsync()')) { throw 'Versão do sincronizador incompatível.' }
$novo = @'
        private async Task ProcessarPesquisaSatisfacaoAsync()
        {
            using var scope = _scopeFactory.CreateScope();
            using var conn = GetConn();
            await EncerramentoWhatsApp.ProcessarAsync(conn,
                scope.ServiceProvider.GetRequiredService<ParametroDinamicoService>(),
                ObterInstanciaPorTicketAsync, _logger);
        }

'@
[IO.File]::WriteAllText((Resolve-Path -LiteralPath $arquivo).Path, $s.Substring(0,$i)+$novo+[Environment]::NewLine+$s.Substring($j), [Text.UTF8Encoding]::new($true))