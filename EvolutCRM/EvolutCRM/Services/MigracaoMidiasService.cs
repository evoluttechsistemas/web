using System.Data;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

/// <summary>
/// Tira do banco as imagens e vídeos dos tickets e cards e grava em pasta (<see cref="MidiaArquivo"/>).
///   • TicketChamadoD.Imagem → {Pasta}\tickets\{ano}\{mes}\{Codigo}_img.ext  (caminho em ArquivoImagem)
///   • TicketChamadoD.Video  → {Pasta}\tickets\{ano}\{mes}\{Codigo}_vid.ext  (caminho em ArquivoVideo)
///   • CRMAnotacao.Imagem    → {Pasta}\cards\{ano}\{mes}\{Codigo}_img.ext    (caminho em ArquivoImagem)
///   • TicketChamadoD.Audio  → {Pasta}\audios\tickets\{ano}\{mes}\{Codigo}_aud.ext (caminho em ArquivoAudio)
///   • CRMAnotacao.Audio     → {Pasta}\audios\cards\{ano}\{mes}\{Codigo}_aud.ext   (caminho em ArquivoAudio)
///   Áudio sendo transcrito no momento fica para a próxima rodada.
/// Só mexe em mensagens com mais de 2 dias (o envio do WhatsApp só trabalha nas últimas 24h, então
/// nada pendente perde o anexo) e só no servidor de produção. Vai devagar, uma mensagem por vez,
/// para não pesar no SQL; quando termina o atrasado, confere de novo a cada hora.
/// A coluna de bytes fica 0x (vazia, não NULL) para o resto do sistema continuar vendo que tem anexo.
/// </summary>
public class MigracaoMidiasService : BackgroundService
{
    private const int DiasNoBanco = 2;
    private const int Lote = 25;

    private readonly IConfiguration _config;

    public MigracaoMidiasService(IConfiguration config)
    {
        _config = config;
    }

    private SqlConnection CriarConexao() => new(_config.GetConnectionString("Connection"));

    private sealed record Alvo(string Tabela, string ColunaBytes, string ColunaArquivo, string ColunaNome, string? ColunaMime,
                               string Pasta, string Sufixo, string ExtPadrao, string FiltroExtra = "");

    private const string NaoTranscrevendo = "AND ISNULL(StatusWhatsApp, '') <> 'transcrevendo'";

    private static readonly Alvo[] Alvos =
    {
        new("TicketChamadoD", "Imagem", "ArquivoImagem", "NomeImagem", null,            "tickets", "img", ".jpg"),
        new("TicketChamadoD", "Video",  "ArquivoVideo",  "VideoFileName", "VideoMimeType", "tickets", "vid", ".mp4"),
        new("CRMAnotacao",    "Imagem", "ArquivoImagem", "NomeImagem", null,            "cards",   "img", ".jpg"),
        new("TicketChamadoD", "Audio",  "ArquivoAudio",  "AudioFileName", "AudioMimeType", "audios/tickets", "aud", ".ogg", NaoTranscrevendo),
        new("CRMAnotacao",    "Audio",  "ArquivoAudio",  "AudioFileName", "AudioMimeType", "audios/cards",   "aud", ".ogg", NaoTranscrevendo),
    };

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!MidiaArquivo.GravaEmArquivo) return; // PC de desenvolvimento: não mexe no banco de produção

        try { await Task.Delay(TimeSpan.FromMinutes(2), ct); } catch { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!PastaGravavel())
                {
                    LogHelper.Log($"[MIDIAS] Pasta {MidiaArquivo.Pasta} não existe ou o HELP não tem permissão de gravar. Migração parada.");
                }
                else
                {
                    await GarantirColunasAsync(ct);
                    foreach (var alvo in Alvos)
                        await MigrarAlvoAsync(alvo, ct);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                LogHelper.Log($"[MIDIAS] Erro: {ex.Message}");
            }

            try { await Task.Delay(TimeSpan.FromHours(1), ct); } catch { return; }
        }
    }

    private static bool PastaGravavel()
    {
        try
        {
            if (!Directory.Exists(MidiaArquivo.Pasta)) return false;
            var teste = Path.Combine(MidiaArquivo.Pasta, ".teste-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(teste, "ok");
            File.Delete(teste);
            return true;
        }
        catch { return false; }
    }

    private async Task GarantirColunasAsync(CancellationToken ct)
    {
        await using var con = CriarConexao();
        await con.OpenAsync(ct);
        await using var cmd = con.CreateCommand();
        cmd.CommandText = @"
IF COL_LENGTH('TicketChamadoD', 'ArquivoImagem') IS NULL ALTER TABLE TicketChamadoD ADD ArquivoImagem NVARCHAR(300) NULL;
IF COL_LENGTH('TicketChamadoD', 'ArquivoVideo')  IS NULL ALTER TABLE TicketChamadoD ADD ArquivoVideo  NVARCHAR(300) NULL;
IF COL_LENGTH('CRMAnotacao',    'ArquivoImagem') IS NULL ALTER TABLE CRMAnotacao    ADD ArquivoImagem NVARCHAR(300) NULL;
IF COL_LENGTH('TicketChamadoD', 'ArquivoAudio')  IS NULL ALTER TABLE TicketChamadoD ADD ArquivoAudio  NVARCHAR(300) NULL;
IF COL_LENGTH('CRMAnotacao',    'ArquivoAudio')  IS NULL ALTER TABLE CRMAnotacao    ADD ArquivoAudio  NVARCHAR(300) NULL;";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task MigrarAlvoAsync(Alvo a, CancellationToken ct)
    {
        int ultimo = 0, movidos = 0, erros = 0;
        long bytesMovidos = 0;

        while (!ct.IsCancellationRequested)
        {
            // Lista só os códigos (sem ler os bytes) andando pela chave: não varre a tabela toda a cada lote
            var codigos = new List<int>();
            await using (var con = CriarConexao())
            {
                await con.OpenAsync(ct);
                await using var cmd = con.CreateCommand();
                cmd.CommandText = $@"
SELECT TOP ({Lote}) Codigo
FROM {a.Tabela}
WHERE Codigo > @Ultimo
  AND {a.ColunaBytes} IS NOT NULL
  AND DATALENGTH({a.ColunaBytes}) > 0
  AND DataHora < DATEADD(DAY, -{DiasNoBanco}, GETDATE())
  {a.FiltroExtra}
ORDER BY Codigo";
                cmd.CommandTimeout = 120;
                cmd.Parameters.Add("@Ultimo", SqlDbType.Int).Value = ultimo;
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct)) codigos.Add(rd.GetInt32(0));
            }

            if (codigos.Count == 0) break;

            foreach (var cod in codigos)
            {
                ultimo = cod;
                try
                {
                    var tam = await MigrarUmAsync(a, cod, ct);
                    if (tam > 0) { movidos++; bytesMovidos += tam; }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    erros++;
                    LogHelper.Log($"[MIDIAS] {a.Tabela}.{a.ColunaBytes} #{cod}: {ex.Message}");
                }

                // devagar: o SQL Express é pequeno e o sistema está em uso
                await Task.Delay(150, ct);
            }
        }

        if (movidos > 0 || erros > 0)
            LogHelper.Log($"[MIDIAS] {a.Tabela}.{a.ColunaBytes}: {movidos} arquivo(s) movidos ({bytesMovidos / 1048576} MB), {erros} erro(s).");
    }

    private async Task<long> MigrarUmAsync(Alvo a, int codigo, CancellationToken ct)
    {
        await using var con = CriarConexao();
        await con.OpenAsync(ct);

        byte[]? dados = null;
        string? nome = null, mime = null;
        DateTime data = DateTime.Now;

        await using (var cmd = con.CreateCommand())
        {
            cmd.CommandText = $@"
SELECT {a.ColunaBytes}, {a.ColunaNome}, {(a.ColunaMime ?? "NULL")}, DataHora
FROM {a.Tabela}
WHERE Codigo = @Codigo AND DATALENGTH({a.ColunaBytes}) > 0";
            cmd.CommandTimeout = 120;
            cmd.Parameters.Add("@Codigo", SqlDbType.Int).Value = codigo;
            await using var rd = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow | CommandBehavior.SequentialAccess, ct);
            if (!await rd.ReadAsync(ct)) return 0;
            dados = (byte[])rd[0];
            nome = rd.IsDBNull(1) ? null : Convert.ToString(rd[1]);
            mime = rd.IsDBNull(2) ? null : Convert.ToString(rd[2]);
            if (!rd.IsDBNull(3)) data = rd.GetDateTime(3);
        }

        if (dados == null || dados.Length == 0) return 0;

        var ext = MidiaArquivo.Extensao(nome, mime, a.ExtPadrao);
        var relativo = $"{a.Pasta}/{data:yyyy}/{data:MM}/{codigo}_{a.Sufixo}{ext}";
        await MidiaArquivo.SalvarAsync(dados, relativo, ct);

        await using (var up = con.CreateCommand())
        {
            // 0x = vazio, mas NÃO nulo: as telas continuam sabendo que a mensagem tem anexo
            up.CommandText = $@"
UPDATE {a.Tabela}
   SET {a.ColunaArquivo} = @Arquivo, {a.ColunaBytes} = 0x
 WHERE Codigo = @Codigo AND DATALENGTH({a.ColunaBytes}) = @Tamanho";
            up.CommandTimeout = 120;
            up.Parameters.Add("@Arquivo", SqlDbType.NVarChar, 300).Value = relativo;
            up.Parameters.Add("@Codigo", SqlDbType.Int).Value = codigo;
            up.Parameters.Add("@Tamanho", SqlDbType.BigInt).Value = (long)dados.Length;
            if (await up.ExecuteNonQueryAsync(ct) == 0) return 0; // mudou no meio: tenta na próxima rodada
        }

        return dados.Length;
    }
}
