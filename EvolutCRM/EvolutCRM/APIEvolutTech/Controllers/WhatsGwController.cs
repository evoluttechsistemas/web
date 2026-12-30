using EvolutCRM.Helpers;
using EvolutCRM.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Data;

namespace EvolutCRM.APIEvolutTech.Controllers
{
    [ApiController]
    [Route("api/whatsgw")]
    public class WhatsGwController : ControllerBase
    {
        private readonly IConfiguration _config;
        private readonly HealthMonitorService _monitor;

        public WhatsGwController(IConfiguration config, HealthMonitorService monitor)
        {
            _config = config;
            _monitor = monitor;
        }

        private SqlConnection GetConn()
        {
            return new SqlConnection(
                _config.GetConnectionString("Connection")
            );
        }

        private async Task<int> ObterCodEmpPorInstanciaAsync(int codInstancia)
        {
            if (codInstancia <= 0)
                return 2;

            try
            {
                using var conn = GetConn();
                await conn.OpenAsync();

                using var cmd = new SqlCommand(@"
SELECT TOP 1 CodEmp
FROM WhatsAppInstancia
WHERE Codigo = @Codigo", conn);

                cmd.Parameters.AddWithValue("@Codigo", codInstancia);

                var result = await cmd.ExecuteScalarAsync();
                var codEmp = result == null || result == DBNull.Value ? 0 : Convert.ToInt32(result);

                return codEmp > 0 ? codEmp : 2;
            }
            catch
            {
                return 2;
            }
        }

        [HttpPost("nova-mensagem")]
        public async Task<IActionResult> NovaMensagemRecebida()
        {
            SqlTransaction transaction = null;
            string contactPhoneNumber = "";
            string contactName = "";
            string waid = "";
            string messageType = "";
            string chatType = "";
            int codInstancia = 0;
            bool ehComercial = false;

            try
            {
                var form = await Request.ReadFormAsync();

                string evento = form["event"].ToString().Trim();
                string apiKey = form["apikey"].ToString().Trim();
                string phoneNumber = form["phone_number"].ToString().Trim();
                contactPhoneNumber = form["contact_phone_number"].ToString().Trim();
                contactName = form["contact_name"].ToString().Trim();
                chatType = form["chat_type"].ToString().Trim();
                string messageId = form["message_id"].ToString().Trim();
                messageType = form["message_type"].ToString().Trim();
                string messageState = form["message_state"].ToString().Trim();
                bool ehEnviadoPeloCelular = messageState.Equals("sent_external", StringComparison.OrdinalIgnoreCase);
                string messageBody = form["message_body"].ToString();
                string messageCaption = form["message_caption"].ToString();
                string groupId = form["group_id"].ToString().Trim();
                waid = form["waid"].ToString().Trim();
                string contextWaid = form["context_waid"].ToString().Trim();
                string contextQuotedTexto = form["context_quoted_texto"].ToString().Trim();
                string messageBodyMimeType = form["message_body_mimetype"].ToString().Trim();
                string messageBodyFileName = form["message_body_filename"].ToString().Trim();
                string messageCustomId = form["message_custom_id"].ToString().Trim();
                string codInstanciaStr = form["cod_instancia"].ToString().Trim();
                int.TryParse(codInstanciaStr, out codInstancia);
                int codEmp = await ObterCodEmpPorInstanciaAsync(codInstancia);

                // ── LOG 1: entrada da requisição ────────────────────────────
                _monitor.Log(LogCategory.Baileys, LogSeverity.Info,
                    $"[WEBHOOK] Entrada — evento={evento} tel={contactPhoneNumber} nome='{contactName}'",
                    $"waid={waid} inst={codInstancia} codEmp={codEmp} type={messageType} state={messageState} " +
                    $"chat={chatType} mime={messageBodyMimeType} file={messageBodyFileName} " +
                    $"bodyLen={messageBody?.Length} caption='{messageCaption}'");

                ehComercial = await VerificarSeComercialAsync(codInstancia);

                int contextType = 0;
                int.TryParse(form["context_type"], out contextType);

                long receivedTimeUnix = 0;
                long.TryParse(form["received_time"], out receivedTimeUnix);

                DateTime? receivedTime = null;
                if (receivedTimeUnix > 0)
                {
                    receivedTime = DateTimeOffset
                        .FromUnixTimeSeconds(receivedTimeUnix)
                        .LocalDateTime;
                }

                bool ehImagem = messageType.Equals("image", StringComparison.OrdinalIgnoreCase)
                             || messageType.Equals("sticker", StringComparison.OrdinalIgnoreCase)
                             || messageBodyMimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

                bool ehAudio = messageType.Equals("ptt", StringComparison.OrdinalIgnoreCase)
                             || messageType.Equals("audio", StringComparison.OrdinalIgnoreCase)
                             || messageBodyMimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase);

                bool ehVideo = messageType.Equals("video", StringComparison.OrdinalIgnoreCase)
                             || messageBodyMimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);

                bool ehDocumento = messageType.Equals("document", StringComparison.OrdinalIgnoreCase)
                             || messageBodyMimeType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)
                             || messageBodyMimeType.StartsWith("application/", StringComparison.OrdinalIgnoreCase)
                             || (!string.IsNullOrWhiteSpace(messageBodyFileName)
                                 && !ehImagem && !ehAudio && !ehVideo
                                 && messageBody?.Length > 100);

                bool ehMidia = ehImagem || ehAudio || ehVideo || ehDocumento;

                byte[]? imagemBytes = null;
                byte[]? audioBytes = null;
                byte[]? videoBytes = null;

                if (ehMidia && !string.IsNullOrWhiteSpace(messageBody))
                {
                    try
                    {
                        byte[] midiaBytes = Convert.FromBase64String(messageBody);
                        if (ehImagem) imagemBytes = midiaBytes;
                        if (ehAudio) audioBytes = midiaBytes;
                        if (ehVideo) videoBytes = midiaBytes;
                        if (ehDocumento) imagemBytes = midiaBytes;

                        _monitor.Log(LogCategory.Baileys, LogSeverity.Info,
                            $"[WEBHOOK] Mídia decodificada OK — {messageType} {midiaBytes.Length} bytes",
                            $"waid={waid} file={messageBodyFileName} mime={messageBodyMimeType}");
                    }
                    catch (Exception exBase64)
                    {
                        ehMidia = false; ehImagem = false; ehAudio = false;
                        ehVideo = false; ehDocumento = false;

                        _monitor.Log(LogCategory.Baileys, LogSeverity.Warning,
                            $"[WEBHOOK] Falha ao decodificar base64 da mídia — {messageType}",
                            $"waid={waid} mime={messageBodyMimeType} erro={exBase64.Message}");
                    }
                }

                string anotacaoFinal = ehMidia
                    ? (string.IsNullOrWhiteSpace(messageCaption) ? "" : messageCaption)
                    : messageBody;

                using var conn = GetConn();
                await conn.OpenAsync();
                transaction = conn.BeginTransaction();
                conn.InfoMessage += (s, e) => { };

                // ── EVENTO STATUS ────────────────────────────────────────────
                if (evento.Equals("status", StringComparison.OrdinalIgnoreCase))
                {
                    await AtualizarStatusMensagemWhatsApp(
                        conn, transaction, waid, messageCustomId, messageId, messageState, codEmp);
                    transaction.Commit();
                    return Ok(new { status = "OK", message = "Status atualizado com sucesso." });
                }

                // ── Verifica duplicidade ─────────────────────────────────────
                using (var cmdExiste = new SqlCommand(@"
SELECT COUNT(1)
FROM WhatsAppMensagemRecebida
WHERE Waid = @Waid", conn, transaction))
                {
                    cmdExiste.Parameters.Add("@Waid", SqlDbType.VarChar).Value = waid ?? "";
                    int existe = Convert.ToInt32(await cmdExiste.ExecuteScalarAsync());

                    if (existe > 0)
                    {
                        transaction.Rollback();
                        _monitor.Log(LogCategory.Baileys, LogSeverity.Info,
                            $"[WEBHOOK] Msg duplicada ignorada — waid={waid}");
                        return Ok(new { status = "OK", message = "Mensagem já recebida anteriormente." });
                    }
                }

                // ── Grava log na tabela base ─────────────────────────────────
                string messageBodyLog = ehMidia
                    ? $"[{messageType.ToUpper()}] {messageBodyFileName} ({messageBodyMimeType})"
                    : messageBody;

                using (var cmd = new SqlCommand(@"
INSERT INTO WhatsAppMensagemRecebida
(
    Evento, ApiKey, PhoneNumber, ContactPhoneNumber, ContactName, ChatType,
    MessageId, MessageType, MessageState, MessageBody, GroupId, Waid,
    ContextType, ContextWaid, ReceivedTimeUnix, ReceivedTime, Processado,
    MessageBodyMimeType, MessageBodyFileName, MessageCustomId
)
VALUES
(
    @Evento, @ApiKey, @PhoneNumber, @ContactPhoneNumber, @ContactName, @ChatType,
    @MessageId, @MessageType, @MessageState, @MessageBody, @GroupId, @Waid,
    @ContextType, @ContextWaid, @ReceivedTimeUnix, @ReceivedTime, 'N',
    @MessageBodyMimeType, @MessageBodyFileName, @MessageCustomId
)", conn, transaction))
                {
                    cmd.Parameters.AddWithValue("@Evento", evento ?? "");
                    cmd.Parameters.AddWithValue("@ApiKey", apiKey ?? "");
                    cmd.Parameters.AddWithValue("@PhoneNumber", ExtrairSoDigitos(phoneNumber, 20));
                    cmd.Parameters.AddWithValue("@ContactPhoneNumber", ExtrairSoDigitos(contactPhoneNumber, 20));
                    cmd.Parameters.AddWithValue("@ContactName", contactName ?? "");
                    cmd.Parameters.AddWithValue("@ChatType", chatType ?? "");
                    cmd.Parameters.AddWithValue("@MessageId", messageId ?? "");
                    cmd.Parameters.AddWithValue("@MessageType", messageType ?? "");
                    cmd.Parameters.AddWithValue("@MessageState", messageState ?? "");
                    cmd.Parameters.Add("@MessageBody", SqlDbType.NVarChar, -1).Value = messageBodyLog ?? "";
                    cmd.Parameters.AddWithValue("@GroupId", groupId ?? "");
                    cmd.Parameters.AddWithValue("@Waid", waid ?? "");
                    cmd.Parameters.AddWithValue("@ContextType", contextType);
                    cmd.Parameters.AddWithValue("@ContextWaid", contextWaid ?? "");
                    cmd.Parameters.AddWithValue("@ReceivedTimeUnix", receivedTimeUnix);
                    cmd.Parameters.Add("@ReceivedTime", SqlDbType.DateTime).Value =
                        receivedTime.HasValue ? (object)receivedTime.Value : DBNull.Value;
                    cmd.Parameters.AddWithValue("@MessageBodyMimeType", messageBodyMimeType ?? "");
                    cmd.Parameters.AddWithValue("@MessageBodyFileName", messageBodyFileName ?? "");
                    cmd.Parameters.AddWithValue("@MessageCustomId", messageCustomId ?? "");

                    await cmd.ExecuteNonQueryAsync();
                }

                // ── LOG 2: gravou na tabela base ─────────────────────────────
                _monitor.Log(LogCategory.Baileys, LogSeverity.Info,
                    $"[WEBHOOK] Gravado em WhatsAppMensagemRecebida — waid={waid}");

                // ── Distribui para Ticket / CRM ──────────────────────────────
                if (chatType.Equals("group", StringComparison.OrdinalIgnoreCase))
                {
                    _monitor.Log(LogCategory.Baileys, LogSeverity.Info,
                        $"[WEBHOOK] Mensagem de grupo ignorada — groupId={groupId}",
                        $"tel={contactPhoneNumber} waid={waid}");
                }
                else if (string.IsNullOrWhiteSpace(contactPhoneNumber))
                {
                    // ── LOG 3: telefone vazio — causa mais comum de ticket não ser criado ──
                    _monitor.Log(LogCategory.Baileys, LogSeverity.Warning,
                        $"[WEBHOOK] contactPhoneNumber vazio — ticket/card NÃO criado",
                        $"waid={waid} inst={codInstancia} nome='{contactName}' event={evento} " +
                        $"phoneNumber={phoneNumber} messageState={messageState}");
                }
                else
                {
                    if (ehComercial)
                    {
                        // ── LOG 4a: fluxo comercial ──────────────────────────
                        _monitor.Log(LogCategory.CRM, LogSeverity.Info,
                            $"[WEBHOOK] Fluxo COMERCIAL — tel={contactPhoneNumber}",
                            $"enviadoCelular={ehEnviadoPeloCelular} waid={waid} inst={codInstancia}");

                        int codCrmc = ehEnviadoPeloCelular
                            ? await BuscarCardComercialExistenteAsync(conn, transaction, contactPhoneNumber, codEmp)
                            : await ObterOuCriarCardComercialAsync(conn, transaction, contactPhoneNumber, contactName, codInstancia, codEmp);

                        if (codCrmc > 0)
                        {
                            _monitor.Log(LogCategory.CRM, LogSeverity.Info,
                                $"[WEBHOOK] Card CRM obtido/criado — codCrmc={codCrmc}",
                                $"tel={contactPhoneNumber} waid={waid}");

                            await InserirMensagemCRMAnotacaoAsync(
                                conn, transaction, codCrmc,
                                anotacaoFinal, waid, messageId, messageCustomId, receivedTime,
                                contactName, contactPhoneNumber,
                                imagemBytes, audioBytes, videoBytes,
                                messageBodyMimeType, messageBodyFileName, codInstancia, codEmp,
                                ehEnviadoPeloCelular);
                        }
                        else
                        {
                            // ── LOG 4b: card não encontrado/criado ───────────
                            _monitor.Log(LogCategory.CRM, LogSeverity.Warning,
                                $"[WEBHOOK] Card CRM NÃO encontrado/criado — mensagem descartada",
                                $"tel={contactPhoneNumber} enviadoCelular={ehEnviadoPeloCelular} " +
                                $"waid={waid} inst={codInstancia}");
                        }
                    }
                    else
                    {
                        // ── LOG 5a: fluxo ticket ─────────────────────────────
                        _monitor.Log(LogCategory.Tickets, LogSeverity.Info,
                            $"[WEBHOOK] Fluxo TICKET — tel={contactPhoneNumber}",
                            $"enviadoCelular={ehEnviadoPeloCelular} waid={waid} inst={codInstancia}");

                        int avaliado = ehEnviadoPeloCelular || ehMidia ? 0 : await RegistrarPesquisaAsync(
                            conn, transaction, codEmp, contactPhoneNumber, anotacaoFinal, waid, codInstancia, receivedTime);
                        int codTicketChamadoC = avaliado > 0 ? avaliado : ehEnviadoPeloCelular
                            ? await BuscarTicketExistenteAsync(conn, transaction, contactPhoneNumber, codEmp)
                            : await ObterOuCriarTicketAsync(conn, transaction, contactPhoneNumber, contactName, chatType, codInstancia, codEmp);

                        if (codTicketChamadoC > 0)
                        {
                            _monitor.Log(LogCategory.Tickets, LogSeverity.Info,
                                $"[WEBHOOK] Ticket obtido/criado — codTicket={codTicketChamadoC}",
                                $"tel={contactPhoneNumber} waid={waid}");

                            await InserirMensagemTicketDAsync(
                                conn, transaction, codTicketChamadoC,
                                anotacaoFinal, waid, messageId, messageCustomId, receivedTime,
                                contactName, contactPhoneNumber,
                                imagemBytes, audioBytes, videoBytes,
                                messageBodyMimeType, messageBodyFileName, codInstancia, codEmp,
                                contextWaid, contextQuotedTexto, ehDocumento, ehEnviadoPeloCelular, avaliado > 0);

                        }
                        else
                        {
                            // ── LOG 5b: ticket não encontrado/criado — o bug que você quer pegar ──
                            _monitor.Log(LogCategory.Tickets, LogSeverity.Warning,
                                $"[WEBHOOK] Ticket NÃO encontrado/criado — mensagem descartada",
                                $"tel={contactPhoneNumber} enviadoCelular={ehEnviadoPeloCelular} " +
                                $"waid={waid} inst={codInstancia} nome='{contactName}' " +
                                $"chatType={chatType} ehMidia={ehMidia} type={messageType}");
                        }
                    }
                }

                transaction.Commit();

                // ── LOG 6: commit OK ─────────────────────────────────────────
                var categoria = ehComercial ? LogCategory.CRM : LogCategory.Tickets;
                var tipoMsg = ehMidia ? $"mídia ({messageType})" : "texto";
                _monitor.Log(categoria, LogSeverity.Info,
                    $"[WEBHOOK] Commit OK — msg recebida de {contactPhoneNumber} — {tipoMsg}",
                    $"waid={waid} inst={codInstancia} nome='{contactName}'");

                return Ok(new { status = "OK", message = "Mensagem recebida com sucesso." });
            }
            catch (Exception ex)
            {
                try { transaction?.Rollback(); } catch { }

                _monitor.LogException(LogCategory.Sistema, ex,
                    $"[WEBHOOK] EXCEÇÃO — tel={contactPhoneNumber} nome='{contactName}' " +
                    $"waid={waid} inst={codInstancia} ehComercial={ehComercial} type={messageType}");

                return StatusCode(500, new { status = "ERRO", detalhe = ex.Message });
            }
        }

        [HttpPost("mensagem-lida")]
        public async Task<IActionResult> MensagemLida([FromBody] MensagemLidaDto dto)
        {
            try
            {
                using var conn = GetConn();
                await conn.OpenAsync();

                using var cmd = new SqlCommand(@"
            UPDATE TicketChamadoD
            SET StatusWhatsApp = 'read',
                DataHoraStatusWhatsApp = GETDATE()
            WHERE WaidWhatsApp = @Waid
              AND ISNULL(StatusWhatsApp,'') NOT IN ('read','deleted')", conn);

                cmd.Parameters.AddWithValue("@Waid", dto.Waid ?? "");
                int afetados = await cmd.ExecuteNonQueryAsync();

                // Comercial: marca como lida também a mensagem do card
                if (!string.IsNullOrWhiteSpace(dto.Waid))
                {
                    using var cmdCrm = new SqlCommand(@"
            UPDATE CRMAnotacao
            SET StatusWhatsApp = 'read',
                DataHoraStatusWhatsApp = GETDATE()
            WHERE WaidWhatsApp = @Waid
              AND ISNULL(EnvioCliente, 'N') <> 'S'
              AND ISNULL(StatusWhatsApp,'') NOT IN ('read','deleted','interno')", conn);
                    cmdCrm.Parameters.AddWithValue("@Waid", dto.Waid);
                    afetados += await cmdCrm.ExecuteNonQueryAsync();
                }                        // ← MUDOU: captura o retorno

                if (afetados > 0)                                                       // ← ADD
                    _monitor.Log(LogCategory.Tickets, LogSeverity.Info,                // ← ADD
                        $"Msg marcada como lida — waid={dto.Waid}");                   // ← ADD

                return Ok(new { status = "OK" });
            }
            catch (Exception ex)
            {
                _monitor.LogException(LogCategory.Tickets, ex,                         // ← ADD
                    $"MensagemLida waid={dto.Waid}");                                  // ← ADD
                return StatusCode(500, new { status = "ERRO", detalhe = ex.Message });
            }
        }

        // Cliente editou uma mensagem no WhatsApp: o BaileysHelp manda o waid da mensagem ORIGINAL e o texto novo.
        // Troca o texto no ticket / card e marca como editada (a tela mostra "✏️ editada").
        // Se a mensagem original não estiver no HELP, devolve atualizadas=0 e o BaileysHelp grava a edição como mensagem nova.
        [HttpPost("mensagem-editada")]
        public async Task<IActionResult> MensagemEditada([FromBody] MensagemEditadaDto dto)
        {
            var waid = (dto?.Waid ?? "").Trim();
            var texto = (dto?.Texto ?? "").Trim();
            if (waid.Length == 0 || texto.Length == 0)
                return BadRequest(new { status = "ERRO", detalhe = "waid e texto são obrigatórios" });
            try
            {
                using var conn = GetConn();
                await conn.OpenAsync();
                int afetados = 0;
                foreach (var tabela in new[] { "TicketChamadoD", "CRMAnotacao" })
                {
                    // Só mensagem recebida do cliente (não mexe em mensagem enviada pela equipe nem em nota interna)
                    using var cmd = new SqlCommand($@"
UPDATE {tabela}
SET Anotacao = @Texto,
    Alterado = 'S'
WHERE WaidWhatsApp = @Waid
  AND ISNULL(EnvioCliente, 'N') = 'S'
  AND ISNULL(MensagemExcluida, 'N') <> 'S'", conn);
                    cmd.Parameters.Add("@Texto", SqlDbType.NVarChar, -1).Value = texto.Length > 4000 ? texto[..4000] : texto;
                    cmd.Parameters.Add("@Waid", SqlDbType.VarChar, 200).Value = waid;
                    afetados += await cmd.ExecuteNonQueryAsync();
                }

                _monitor.Log(LogCategory.Tickets, LogSeverity.Info,
                    $"[WEBHOOK] Mensagem editada pelo cliente — waid={waid} atualizadas={afetados}");
                return Ok(new { status = "OK", atualizadas = afetados });
            }
            catch (Exception ex)
            {
                _monitor.LogException(LogCategory.Tickets, ex, $"MensagemEditada waid={waid}");
                return StatusCode(500, new { status = "ERRO", detalhe = ex.Message });
            }
        }

        // Cliente reagiu (👍, ❤️...) a uma mensagem no WhatsApp: guarda a reação na própria mensagem,
        // em vez de criar uma mensagem em branco. Reação vazia = cliente tirou a reação.
        [HttpPost("mensagem-reacao")]
        public async Task<IActionResult> MensagemReacao([FromBody] MensagemReacaoDto dto)
        {
            var waid = (dto?.Waid ?? "").Trim();
            var reacao = (dto?.Reacao ?? "").Trim();
            if (waid.Length == 0)
                return BadRequest(new { status = "ERRO", detalhe = "waid é obrigatório" });
            if (reacao.Length > 30) reacao = reacao[..30];
            try
            {
                using var conn = GetConn();
                await conn.OpenAsync();
                int afetados = 0;
                foreach (var tabela in new[] { "TicketChamadoD", "CRMAnotacao" })
                {
                    using var cmd = new SqlCommand($@"
UPDATE {tabela}
SET ReacaoCliente = @Reacao
WHERE WaidWhatsApp = @Waid", conn);
                    cmd.Parameters.Add("@Reacao", SqlDbType.NVarChar, 30).Value = reacao;
                    cmd.Parameters.Add("@Waid", SqlDbType.VarChar, 200).Value = waid;
                    afetados += await cmd.ExecuteNonQueryAsync();
                }
                return Ok(new { status = "OK", atualizadas = afetados });
            }
            catch (Exception ex)
            {
                _monitor.LogException(LogCategory.Tickets, ex, $"MensagemReacao waid={waid}");
                return StatusCode(500, new { status = "ERRO", detalhe = ex.Message });
            }
        }

        public class MensagemReacaoDto
        {
            public string Waid { get; set; } = "";
            public string Reacao { get; set; } = "";
        }

        public class MensagemEditadaDto
        {
            public string Waid { get; set; } = "";
            public string Texto { get; set; } = "";
        }

        public class MensagemLidaDto
        {
            public string Waid { get; set; } = "";
            public int CodInstancia { get; set; }
        }

        // =========================================================
        // BUSCA TICKET DE HOJE OU CRIA UM NOVO (sem alteração)
        // =========================================================
        private async Task<int> ObterOuCriarTicketAsync(
    SqlConnection conn,
    SqlTransaction transaction,
    string telefoneWhatsAppBruto,
    string contactName,
    string chatType,
    int codInstancia,
    int codEmp)
        {
            // Canônico p/ GRAVAR e todas as variantes p/ BUSCAR
            string telefoneWhatsApp = new string((telefoneWhatsAppBruto ?? "").Where(char.IsDigit).ToArray());
            var variantes = TelefoneBR.GerarVariantes(telefoneWhatsAppBruto);
            if (variantes.Count == 0) variantes = new List<string> { telefoneWhatsApp };

            var pTel = variantes.Select((_, i) => "@T" + i).ToList();
            string inTel = string.Join(",", pTel);

            // Limpa formatação da coluna p/ comparar só dígitos (cobre dados antigos)
            const string LIMPA_TEL =
                "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(TelefoneWhatsApp,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";

            int? codigoTicketExistente = null;
            int situacaoAtual = 0;

            using (var cmdBusca = new SqlCommand($@"
        SELECT TOP 1 Codigo, ISNULL(CodSituacao, 1) AS CodSituacao
        FROM TicketChamadoC WITH (UPDLOCK, ROWLOCK)
        WHERE CodEmp = @CodEmp
          AND {LIMPA_TEL} IN ({inTel})
          AND (
                ISNULL(CodSituacao, 1) <> 3                          -- aberto: reaproveita
                OR DataHoraUltimaGravacao >= DATEADD(HOUR, -24, GETDATE())  -- finalizado <24h: reabre
              )
        ORDER BY Codigo DESC", conn, transaction))
            {
                cmdBusca.CommandTimeout = 10;
                cmdBusca.Parameters.AddWithValue("@CodEmp", codEmp);
                for (int i = 0; i < variantes.Count; i++)
                    cmdBusca.Parameters.AddWithValue(pTel[i], variantes[i]);

                using var reader = await cmdBusca.ExecuteReaderAsync();
                if (await reader.ReadAsync())
                {
                    codigoTicketExistente = reader.GetInt32(0);
                    situacaoAtual = reader.GetInt32(1);
                }
            }

            if (codigoTicketExistente.HasValue)
            {
                if (situacaoAtual == 3) // finalizado mas dentro de 24h → reabre
                {
                    using var cmdReabre = new SqlCommand(@"
                UPDATE TicketChamadoC
                SET CodSituacao = 1, Usuario = 'NOVO', Novo = 'S',
                    CodInstanciaWhatsApp = CASE
                        WHEN @CodInstancia > 0 THEN @CodInstancia
                        ELSE CodInstanciaWhatsApp
                    END
                WHERE Codigo = @Codigo AND CodEmp = @CodEmp", conn, transaction);
                    cmdReabre.Parameters.AddWithValue("@Codigo", codigoTicketExistente.Value);
                    cmdReabre.Parameters.AddWithValue("@CodEmp", codEmp);
                    cmdReabre.Parameters.AddWithValue("@CodInstancia", codInstancia);
                    await cmdReabre.ExecuteNonQueryAsync();
                }
                else
                {
                    // Ticket aberto: fixa a instância no cabeçalho se ainda não tiver
                    using var cmdFixaInst = new SqlCommand(@"
                UPDATE TicketChamadoC
                SET CodInstanciaWhatsApp = @CodInstancia
                WHERE Codigo = @Codigo
                  AND CodEmp = @CodEmp
                  AND CodInstanciaWhatsApp IS NULL
                  AND @CodInstancia > 0", conn, transaction);
                    cmdFixaInst.Parameters.AddWithValue("@Codigo", codigoTicketExistente.Value);
                    cmdFixaInst.Parameters.AddWithValue("@CodEmp", codEmp);
                    cmdFixaInst.Parameters.AddWithValue("@CodInstancia", codInstancia);
                    await cmdFixaInst.ExecuteNonQueryAsync();
                }

                return codigoTicketExistente.Value;
            }

            // ── Cliente ──────────────────────────────────────────────────────────
            //  1º) histórico de tickets deste número (vínculo feito manualmente num ticket anterior)
            //  2º) cadastro de Clientes (Celular OU Telefone)
            //  Antes só existia o 2º: quem chamava de um número que não está no cadastro do cliente
            //  voltava sem cliente sempre que um ticket novo era criado (finalizado há mais de 24h).
            int codClienteEncontrado = 0;
            string nomeClienteEncontrado = "";

            var pCli = variantes.Select((_, i) => "@C" + i).ToList();
            string inCli = string.Join(",", pCli);

            const string LIMPA_FMT =
                "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL({0},''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";

            string limpaCelular = string.Format(LIMPA_FMT, "Celular");
            string limpaTelefone = string.Format(LIMPA_FMT, "Telefone");
            string limpaTelTicket = string.Format(LIMPA_FMT, "T.TelefoneWhatsApp");

            // 1º) Último ticket deste número que tenha cliente vinculado
            using (var cmdHistorico = new SqlCommand($@"
        SELECT TOP 1 T.CodCliente, ISNULL(C.Nome, '')
        FROM TicketChamadoC T
        LEFT JOIN Cliente C ON C.Codigo = T.CodCliente AND C.CodEmp = T.CodEmp
        WHERE T.CodEmp = @CodEmp
          AND ISNULL(T.CodCliente, 0) > 0
          AND {limpaTelTicket} IN ({inCli})
          -- ignora cadastros cujo nome é só um número de telefone (criados por engano)
          AND C.Codigo IS NOT NULL
          AND ISNULL(C.Nome, '') LIKE '%[^0-9 ()+.-]%' 
        ORDER BY T.Codigo DESC", conn, transaction))
            {
                cmdHistorico.CommandTimeout = 10;
                cmdHistorico.Parameters.AddWithValue("@CodEmp", codEmp);
                for (int i = 0; i < variantes.Count; i++)
                    cmdHistorico.Parameters.AddWithValue(pCli[i], variantes[i]);

                using var readerHist = await cmdHistorico.ExecuteReaderAsync();
                if (await readerHist.ReadAsync())
                {
                    codClienteEncontrado = readerHist.GetInt32(0);
                    nomeClienteEncontrado = readerHist.GetString(1);
                }
            }

            // 2º) Não achou no histórico: procura no cadastro de Clientes
            if (codClienteEncontrado <= 0)
            using (var cmdCliente = new SqlCommand($@"
        SELECT TOP 1 Codigo, ISNULL(Nome,'')
        FROM Cliente
        WHERE CodEmp = @CodEmp
          AND ISNULL(Nome, '') LIKE '%[^0-9 ()+.-]%'
          AND (
               {limpaCelular}  IN ({inCli})
            OR {limpaTelefone} IN ({inCli})
          )
        ORDER BY Codigo DESC", conn, transaction))
            {
                cmdCliente.Parameters.AddWithValue("@CodEmp", codEmp);
                for (int i = 0; i < variantes.Count; i++)
                    cmdCliente.Parameters.AddWithValue(pCli[i], variantes[i]);

                using var readerCliente = await cmdCliente.ExecuteReaderAsync();
                if (await readerCliente.ReadAsync())
                {
                    codClienteEncontrado = readerCliente.GetInt32(0);
                    nomeClienteEncontrado = readerCliente.GetString(1);
                }
            }

            string nomeParaAssunto = !string.IsNullOrWhiteSpace(nomeClienteEncontrado)
                ? nomeClienteEncontrado
                : (contactName ?? "");

            // Contato: usa o último nome que o atendente deixou num ticket deste telefone
            // (antes todo ticket novo voltava para o nome do cliente/WhatsApp)
            string ultimoContato = "";
            using (var cmdContato = new SqlCommand($@"
        SELECT TOP 1 LTRIM(RTRIM(T.UsuarioAbertura))
        FROM TicketChamadoC T
        WHERE T.CodEmp = @CodEmp
          AND {limpaTelTicket} IN ({inCli})
          AND LTRIM(RTRIM(ISNULL(T.UsuarioAbertura, ''))) <> ''
        ORDER BY T.Codigo DESC", conn, transaction))
            {
                cmdContato.CommandTimeout = 10;
                cmdContato.Parameters.AddWithValue("@CodEmp", codEmp);
                for (int i = 0; i < variantes.Count; i++)
                    cmdContato.Parameters.AddWithValue(pCli[i], variantes[i]);
                ultimoContato = (await cmdContato.ExecuteScalarAsync())?.ToString()?.Trim() ?? "";
            }

            using (var cmdInsere = new SqlCommand(@"
        DECLARE @NovoTicket TABLE (Codigo INT);

        INSERT INTO TicketChamadoC
        (
            CodEmp, Status, CodSituacao, CodSetor, DataAbertura, DataHoraAbertura, Usuario,
            CodCliente, Assunto, UsuarioAbertura,
            TelefoneWhatsApp, ChatTipo, Novo, CodInstanciaWhatsApp
        )
        OUTPUT INSERTED.Codigo INTO @NovoTicket
        VALUES
        (
            @CodEmp, 1, 1, 1, CAST(GETDATE() AS DATE), GETDATE(), 'NOVO',
            @CodCliente, @Assunto, @UsuarioAbertura,
            @TelefoneWhatsApp, @ChatTipo, 'S', @CodInstancia
        );

        SELECT Codigo FROM @NovoTicket;", conn, transaction))
            {
                // Truncagem defensiva — espelha exatamente o schema de TicketChamadoC
                string assuntoSeguro = (nomeParaAssunto ?? "").Trim();
                string usuarioAberturaSeguro = !string.IsNullOrWhiteSpace(ultimoContato) ? ultimoContato : assuntoSeguro;
                string telefoneSeguro = (telefoneWhatsApp ?? "").Trim();
                string chatTipoSeguro = (chatType ?? "user").Trim();

                if (assuntoSeguro.Length > 150) assuntoSeguro = assuntoSeguro[..150];
                if (usuarioAberturaSeguro.Length > 50) usuarioAberturaSeguro = usuarioAberturaSeguro[..50];
                if (telefoneSeguro.Length > 30) telefoneSeguro = telefoneSeguro[..30];
                if (chatTipoSeguro.Length > 20) chatTipoSeguro = chatTipoSeguro[..20];

                cmdInsere.Parameters.AddWithValue("@CodEmp", codEmp);
                cmdInsere.Parameters.Add("@CodCliente", SqlDbType.Int).Value =
                    codClienteEncontrado > 0 ? codClienteEncontrado : (object)DBNull.Value;
                cmdInsere.Parameters.AddWithValue("@Assunto", assuntoSeguro);
                cmdInsere.Parameters.AddWithValue("@UsuarioAbertura", usuarioAberturaSeguro);
                cmdInsere.Parameters.AddWithValue("@TelefoneWhatsApp", telefoneSeguro);
                cmdInsere.Parameters.AddWithValue("@ChatTipo", chatTipoSeguro);
                cmdInsere.Parameters.Add("@CodInstancia", SqlDbType.Int).Value =
                    codInstancia > 0 ? codInstancia : (object)DBNull.Value;

                var novoCodigo = await cmdInsere.ExecuteScalarAsync();
                return Convert.ToInt32(novoCodigo);
            }
        }

        // =========================================================
        // INSERE MENSAGEM EM TicketChamadoD
        // Agora aceita bytes de imagem / áudio / vídeo e grava nas
        // colunas corretas para o HELP exibir automaticamente.
        // =========================================================
        private async Task InserirMensagemTicketDAsync(
    SqlConnection conn,
    SqlTransaction transaction,
    int codTicketChamadoC,
    string anotacao,
    string waid,
    string messageId,
    string messageCustomId,
    DateTime? dataHora,
    string contactName,
    string telefoneWhatsAppBruto,
    byte[]? imagemBytes = null,
    byte[]? audioBytes = null,
    byte[]? videoBytes = null,
    string? mimeType = null,
    string? fileName = null,
    int codInstancia = 0,
    int codEmp = 2,
    string contextWaid = "",
    string contextQuotedTexto = "",
    bool ehDocumento = false,
    bool ehEnviadoPeloCelular = false, bool avaliacao = false)
        {
            bool temImagem = imagemBytes != null && imagemBytes.Length > 0;
            bool temAudio = audioBytes != null && audioBytes.Length > 0;
            bool temVideo = videoBytes != null && videoBytes.Length > 0;

            // ── Resolve mensagem citada pelo WaId ────────────────────────
            int? codMensagemRespondida = null;
            string textoMensagemRespondida = "";
            string usuarioMensagemRespondida = "";
            string envioCliente = (ehEnviadoPeloCelular ||
    string.Equals(contactName?.Trim(), "WhatsApp", StringComparison.OrdinalIgnoreCase))
    ? "N" : "S";
            string usuarioMensagem = ehEnviadoPeloCelular
    ? "Por Whats"
    : (string.IsNullOrWhiteSpace(contactName) ? "CLIENTE" : contactName.Trim());

            if (usuarioMensagem.Length > 50)
                usuarioMensagem = usuarioMensagem.Substring(0, 50);

            // WhatsAppEnviado: já foi enviado, não precisa reenviar
            string whatsAppEnviado = ehEnviadoPeloCelular ? "S" : (string)null!; // NULL = aguarda envio
            string statusWhatsApp = ehEnviadoPeloCelular ? "sent_external" : "received";

            if (!string.IsNullOrWhiteSpace(contextWaid))
            {
                // Procura a mensagem marcada pelo id do WhatsApp (gravado em WaidWhatsApp ou MessageIdWhatsApp).
                // Primeiro neste ticket; senão em qualquer ticket da empresa (cliente respondendo uma mensagem
                // de um atendimento anterior). Guarda o código nos dois casos: no ticket, se for deste, a tela
                // rola até ela; se for de outro, abre o trecho daquela conversa ali mesmo.
                using var cmdQuoted = new SqlCommand(@"
            SELECT TOP 1
                   Codigo,
                   ISNULL(Anotacao, ''),
                   ISNULL(Usuario, '')
            FROM TicketChamadoD
            WHERE CodEmp = @CodEmp
              AND (WaidWhatsApp = @ContextWaid OR MessageIdWhatsApp = @ContextWaid)
            ORDER BY CASE WHEN CodTicketChamadoC = @CodTicket THEN 0 ELSE 1 END, Codigo DESC", conn, transaction);

                cmdQuoted.Parameters.AddWithValue("@ContextWaid", contextWaid);
                cmdQuoted.Parameters.AddWithValue("@CodTicket", codTicketChamadoC);
                cmdQuoted.Parameters.AddWithValue("@CodEmp", codEmp);

                using var rdQ = await cmdQuoted.ExecuteReaderAsync();
                if (await rdQ.ReadAsync())
                {
                    codMensagemRespondida = rdQ.IsDBNull(0) ? null : rdQ.GetInt32(0);
                    textoMensagemRespondida = rdQ.IsDBNull(1) ? "" : rdQ.GetString(1);
                    usuarioMensagemRespondida = rdQ.IsDBNull(2) ? "" : rdQ.GetString(2);
                    // Mídia sem texto no banco: usa a descrição que veio do Baileys
                    if (string.IsNullOrWhiteSpace(textoMensagemRespondida)) textoMensagemRespondida = contextQuotedTexto ?? "";
                }
                else
                {
                    // Mensagem citada não encontrada no banco (antiga ou de outra sessão)
                    // Usa o texto que veio do Node como fallback
                    textoMensagemRespondida = contextQuotedTexto ?? "";
                }

                // Mesmo sem achar nada, mostra no ticket que o cliente respondeu marcando uma mensagem
                if (string.IsNullOrWhiteSpace(textoMensagemRespondida))
                    textoMensagemRespondida = "Mensagem anterior (não disponível no HELP)";
            }

            // O número que veio do webhook JÁ é o JID real do WhatsApp.
            // Normalizar aqui gera um número inexistente e as respostas não chegam.
            string telefoneWhatsApp = new string((telefoneWhatsAppBruto ?? "").Where(char.IsDigit).ToArray());

            using var cmd = new SqlCommand(@"
INSERT INTO TicketChamadoD
(
    CodEmp, CodTicketChamadoC, Anotacao, DataHora, Usuario,
    TelefoneWhatsApp,
    WaidWhatsApp, MessageIdWhatsApp, MessageCustomIdWhatsApp,
    WhatsAppEnviado, EnvioCliente, StatusWhatsApp, DataHoraStatusWhatsApp, LidoSuporte,
    Imagem,      NomeImagem,
    Audio,       AudioMimeType,  AudioFileName,
    Video,       VideoMimeType,  VideoFileName,
    CodInstancia,
    CodMensagemRespondida, TextoMensagemRespondida, UsuarioMensagemRespondida
)
VALUES
(
    @CodEmp, @CodTicketChamadoC, @Anotacao, @DataHora, @Usuario,
    @TelefoneWhatsApp,
    @WaidWhatsApp, @MessageIdWhatsApp, @MessageCustomIdWhatsApp,
    @WhatsAppEnviado, @EnvioCliente, @StatusWhatsApp, GETDATE(), @LidoSuporte,
    @Imagem,     @NomeImagem,
    @Audio,      @AudioMimeType, @AudioFileName,
    @Video,      @VideoMimeType, @VideoFileName,
    @CodInstancia,
    @CodMensagemRespondida, @TextoMensagemRespondida, @UsuarioMensagemRespondida
)", conn, transaction);

            cmd.Parameters.AddWithValue("@CodEmp", codEmp);
            cmd.Parameters.AddWithValue("@CodTicketChamadoC", codTicketChamadoC);
            cmd.Parameters.Add("@Anotacao", SqlDbType.NVarChar, -1).Value = anotacao ?? "";
            cmd.Parameters.AddWithValue("@DataHora", dataHora ?? DateTime.Now);
            cmd.Parameters.Add("@Usuario", SqlDbType.VarChar, 50).Value = usuarioMensagem;
            cmd.Parameters.AddWithValue("@WaidWhatsApp", waid ?? "");
            cmd.Parameters.AddWithValue("@MessageIdWhatsApp", messageId ?? "");
            cmd.Parameters.AddWithValue("@MessageCustomIdWhatsApp", messageCustomId ?? "");
            cmd.Parameters.Add("@TelefoneWhatsApp", SqlDbType.VarChar, 30).Value = telefoneWhatsApp ?? "";
            cmd.Parameters.Add("@CodInstancia", SqlDbType.Int).Value =
                codInstancia > 0 ? codInstancia : (object)DBNull.Value;
            cmd.Parameters.Add("@WhatsAppEnviado", SqlDbType.Char, 1).Value =
    ehEnviadoPeloCelular ? "S" : (object)DBNull.Value;
            cmd.Parameters.Add("@EnvioCliente", SqlDbType.Char, 1).Value = envioCliente;
            cmd.Parameters.Add("@StatusWhatsApp", SqlDbType.VarChar, 30).Value = statusWhatsApp;
            cmd.Parameters.Add("@LidoSuporte", SqlDbType.Char, 1).Value =
    ehEnviadoPeloCelular || avaliacao ? "S" : "N";

            // Imagem
            cmd.Parameters.Add("@Imagem", SqlDbType.VarBinary, -1).Value =
                temImagem ? (object)imagemBytes! : DBNull.Value;

            string nomeImagemFinal = !string.IsNullOrWhiteSpace(fileName)
                ? fileName
                : (ehDocumento ? "documento.pdf" : "imagem-whatsapp.jpg");

            cmd.Parameters.Add("@NomeImagem", SqlDbType.NVarChar, 255).Value =
                temImagem ? (object)nomeImagemFinal : DBNull.Value;

            // Áudio
            cmd.Parameters.Add("@Audio", SqlDbType.VarBinary, -1).Value =
                temAudio ? (object)audioBytes! : DBNull.Value;
            cmd.Parameters.Add("@AudioMimeType", SqlDbType.VarChar, 200).Value =
                temAudio ? "audio/ogg; codecs=opus" : (object)DBNull.Value;
            cmd.Parameters.Add("@AudioFileName", SqlDbType.VarChar, 255).Value =
                temAudio ? "file.ogg" : (object)DBNull.Value;

            // Vídeo
            cmd.Parameters.Add("@Video", SqlDbType.VarBinary, -1).Value =
                temVideo ? (object)videoBytes! : DBNull.Value;
            cmd.Parameters.Add("@VideoMimeType", SqlDbType.VarChar, 200).Value =
                temVideo ? (object)(mimeType ?? "video/mp4") : (object)DBNull.Value;
            cmd.Parameters.Add("@VideoFileName", SqlDbType.VarChar, 255).Value =
                temVideo ? (object)(fileName ?? "video.mp4") : (object)DBNull.Value;

            // Mensagem citada
            cmd.Parameters.Add("@CodMensagemRespondida", SqlDbType.Int).Value =
                codMensagemRespondida.HasValue ? codMensagemRespondida.Value : (object)DBNull.Value;
            cmd.Parameters.Add("@TextoMensagemRespondida", SqlDbType.NVarChar, 500).Value =
                textoMensagemRespondida.Length > 500
                    ? textoMensagemRespondida.Substring(0, 500)
                    : textoMensagemRespondida;
            cmd.Parameters.Add("@UsuarioMensagemRespondida", SqlDbType.VarChar, 100).Value =
                usuarioMensagemRespondida.Length > 100
                    ? usuarioMensagemRespondida.Substring(0, 100)
                    : usuarioMensagemRespondida;

            // ── Depois ──
            await cmd.ExecuteNonQueryAsync();

            // Resposta enviada pelo próprio atendente via celular:
            // baixa o alerta "Novo" do ticket, já que ele respondeu por fora.
            if (ehEnviadoPeloCelular)
            {
                using var cmdBaixaNovo = new SqlCommand(@"
                    UPDATE TicketChamadoC
                    SET Novo = 'N',
                        DataHoraUltimaGravacao = GETDATE()
                    WHERE Codigo = @Cod AND CodEmp = @CodEmp", conn, transaction);
                cmdBaixaNovo.Parameters.AddWithValue("@Cod", codTicketChamadoC);
                cmdBaixaNovo.Parameters.AddWithValue("@CodEmp", codEmp);
                await cmdBaixaNovo.ExecuteNonQueryAsync();

                // Marca as mensagens pendentes do cliente como lidas pelo suporte
                using var cmdLido = new SqlCommand(@"
                    UPDATE TicketChamadoD
                    SET LidoSuporte = 'S'
                    WHERE CodTicketChamadoC = @Cod
                      AND CodEmp = @CodEmp
                      AND ISNULL(EnvioCliente,'N') = 'S'
                      AND ISNULL(LidoSuporte,'N') <> 'S'", conn, transaction);
                cmdLido.Parameters.AddWithValue("@Cod", codTicketChamadoC);
                cmdLido.Parameters.AddWithValue("@CodEmp", codEmp);
                await cmdLido.ExecuteNonQueryAsync();
            }
            else if (!avaliacao && envioCliente == "S")
            {
                // Mensagem do cliente num ticket que já existia: marca como novidade e registra a
                // movimentação. Antes só ticket criado/reaberto ficava "Novo": no ticket que já tinha
                // responsável a hora não mudava, o HELP achava que o atendente já tinha visto e não avisava.
                using var cmdNovidade = new SqlCommand(@"
                    UPDATE TicketChamadoC
                    SET Novo = 'S',
                        DataHoraUltimaGravacao = GETDATE(),
                        UsuarioUltimaGravacao = 'WHATSAPP'
                    WHERE Codigo = @Cod AND CodEmp = @CodEmp", conn, transaction);
                cmdNovidade.Parameters.AddWithValue("@Cod", codTicketChamadoC);
                cmdNovidade.Parameters.AddWithValue("@CodEmp", codEmp);
                await cmdNovidade.ExecuteNonQueryAsync();
            }
        }

        // =========================================================
        // ATUALIZA STATUS DA MENSAGEM (sem alteração)
        // =========================================================
        private async Task AtualizarStatusMensagemWhatsApp(
            SqlConnection conn,
            SqlTransaction transaction,
            string waid,
            string messageCustomId,
            string messageId,
            string messageState,
            int codEmp)
        {
            using var cmd = new SqlCommand(@"
UPDATE TicketChamadoD
SET
    StatusWhatsApp = @StatusWhatsApp,
    WaidWhatsApp = CASE
        WHEN ISNULL(@WaidWhatsApp, '') <> '' THEN @WaidWhatsApp
        ELSE WaidWhatsApp
    END,
    MessageIdWhatsApp = CASE
        WHEN ISNULL(@MessageIdWhatsApp, '') <> '' THEN @MessageIdWhatsApp
        ELSE MessageIdWhatsApp
    END,
    DataHoraStatusWhatsApp = GETDATE()
WHERE CodEmp = @CodEmp
  AND (
    (NULLIF(@MessageCustomIdWhatsApp, '') IS NOT NULL AND MessageCustomIdWhatsApp = @MessageCustomIdWhatsApp)
    OR (NULLIF(@WaidWhatsApp, '')        IS NOT NULL AND WaidWhatsApp        = @WaidWhatsApp)
    OR (NULLIF(@MessageIdWhatsApp, '')   IS NOT NULL AND MessageIdWhatsApp   = @MessageIdWhatsApp)
  )
", conn, transaction);

            cmd.Parameters.AddWithValue("@CodEmp", codEmp);
            cmd.Parameters.AddWithValue("@StatusWhatsApp", messageState ?? "");
            cmd.Parameters.AddWithValue("@WaidWhatsApp", waid ?? "");
            cmd.Parameters.AddWithValue("@MessageCustomIdWhatsApp", messageCustomId ?? "");
            cmd.Parameters.AddWithValue("@MessageIdWhatsApp", messageId ?? "");

            await cmd.ExecuteNonQueryAsync();

            // ── COMERCIAL (CRMAnotacao): antes o status só era gravado nos tickets e o card
            //    ficava sempre em "Enviado". Só avança (um 'delivered' atrasado não apaga 'read').
            int codigoCustomComercial = 0;
            if (!string.IsNullOrWhiteSpace(messageCustomId)
                && messageCustomId.StartsWith("COMERCIAL_", StringComparison.OrdinalIgnoreCase))
                int.TryParse(messageCustomId.Substring("COMERCIAL_".Length), out codigoCustomComercial);

            const string RANK_NOVO = @"CASE LOWER(@StatusWhatsApp)
        WHEN 'read' THEN 3 WHEN 'read_ack' THEN 3 WHEN 'played' THEN 3
        WHEN 'delivered' THEN 2 WHEN 'delivery_ack' THEN 2 WHEN 'delivered2user' THEN 2
        WHEN 'sent' THEN 1 ELSE 0 END";
            const string RANK_ATUAL = @"CASE LOWER(ISNULL(StatusWhatsApp, ''))
        WHEN 'read' THEN 3 WHEN 'read_ack' THEN 3 WHEN 'played' THEN 3
        WHEN 'delivered' THEN 2 WHEN 'delivery_ack' THEN 2 WHEN 'delivered2user' THEN 2
        WHEN 'sent' THEN 1 ELSE 0 END";

            using var cmdCrm = new SqlCommand($@"
UPDATE CRMAnotacao
SET StatusWhatsApp = @StatusWhatsApp,
    DataHoraStatusWhatsApp = GETDATE()
WHERE CodEmp = @CodEmp
  AND ISNULL(EnvioCliente, 'N') <> 'S'
  AND ISNULL(StatusWhatsApp, '') NOT IN ('deleted', 'interno', 'transcrevendo', 'transcricao_erro')
  AND (
        (NULLIF(@MessageCustomIdWhatsApp, '') IS NOT NULL AND MessageCustomIdWhatsApp = @MessageCustomIdWhatsApp)
     OR (@CodigoCustom > 0 AND Codigo = @CodigoCustom)
     OR (NULLIF(@WaidWhatsApp, '')        IS NOT NULL AND WaidWhatsApp        = @WaidWhatsApp)
     OR (NULLIF(@MessageIdWhatsApp, '')   IS NOT NULL AND MessageIdWhatsApp   = @MessageIdWhatsApp)
  )
  AND ({RANK_NOVO}) > ({RANK_ATUAL})", conn, transaction);

            cmdCrm.Parameters.AddWithValue("@CodEmp", codEmp);
            cmdCrm.Parameters.AddWithValue("@StatusWhatsApp", messageState ?? "");
            cmdCrm.Parameters.AddWithValue("@WaidWhatsApp", waid ?? "");
            cmdCrm.Parameters.AddWithValue("@MessageCustomIdWhatsApp", messageCustomId ?? "");
            cmdCrm.Parameters.AddWithValue("@MessageIdWhatsApp", messageId ?? "");
            cmdCrm.Parameters.AddWithValue("@CodigoCustom", codigoCustomComercial);

            await cmdCrm.ExecuteNonQueryAsync();
        }

        // =========================================================
        // HELPERS (sem alteração)
        // =========================================================
        private string ExtrairSoDigitos(string valor, int tamanhoMaximo)
        {
            string digitos = new string((valor ?? "").Where(char.IsDigit).ToArray());
            if (digitos.Length > tamanhoMaximo)
                digitos = digitos.Substring(0, tamanhoMaximo);
            return digitos;
        }


        // =========================================================
        // BUSCA CARD COMERCIAL DE HOJE OU CRIA UM NOVO
        // Mesma lógica do ticket: reaproveita dentro do dia,
        // reabre se estiver finalizado, mantém o funil anterior
        // =========================================================
        private async Task<int> ObterOuCriarCardComercialAsync(
    SqlConnection conn,
    SqlTransaction transaction,
    string telefoneWhatsAppBruto,
    string contactName,
    int codInstancia,
    int codEmp)
        {
            string telefone = TelefoneBR.Normalizar(telefoneWhatsAppBruto); // canônico p/ gravar
            using (var lockCard = new SqlCommand(@"
                DECLARE @resultado INT;
                EXEC @resultado = sys.sp_getapplock @Resource = @Chave, @LockMode = 'Exclusive',
                     @LockOwner = 'Transaction', @LockTimeout = 10000;
                SELECT @resultado;", conn, transaction))
            {
                lockCard.Parameters.AddWithValue("@Chave", $"CRM WhatsApp {codEmp}:{telefone}");
                if (Convert.ToInt32(await lockCard.ExecuteScalarAsync()) < 0)
                    throw new InvalidOperationException("Não foi possível serializar a entrada do WhatsApp Comercial.");
            }
            var variantes = TelefoneBR.GerarVariantes(telefoneWhatsAppBruto);
            if (variantes.Count == 0) variantes = new List<string> { telefone };

            var pTel = variantes.Select((_, i) => "@T" + i).ToList();
            string inTel = string.Join(",", pTel);

            const string LIMPA_WA =
                "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(TelefoneWhatsApp,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";
            const string LIMPA_CEL =
                "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(Celular,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";

            int? codCardExistente = null;
            string? statusAtual = null;
            bool emRecuperacao = false;

            using (var cmdBusca = new SqlCommand($@"
        SELECT TOP 1 Codigo, Status, Funil
        FROM CRMC WITH (UPDLOCK, ROWLOCK)
        WHERE CodEmp = @CodEmp
          AND ({LIMPA_WA} IN ({inTel}) OR {LIMPA_CEL} IN ({inTel}))
          AND (
                UPPER(ISNULL(Status,'')) NOT IN ('FECHADO','CONCLUIDO','PERDIDO','FINALIZADO')
                OR DataHoraUltimaGravacao >= DATEADD(HOUR, -24, GETDATE())
              )
        ORDER BY CASE WHEN UPPER(ISNULL(Status, '')) IN ('FECHADO', 'CONCLUIDO', 'PERDIDO', 'FINALIZADO') THEN 1 ELSE 0 END,
                 Codigo DESC", conn, transaction))
            {
                cmdBusca.CommandTimeout = 10;
                cmdBusca.Parameters.AddWithValue("@CodEmp", codEmp);
                for (int i = 0; i < variantes.Count; i++)
                    cmdBusca.Parameters.AddWithValue(pTel[i], variantes[i]);

                using var rd = await cmdBusca.ExecuteReaderAsync();
                if (await rd.ReadAsync())
                {
                    codCardExistente = rd.GetInt32(0);
                    statusAtual = rd.IsDBNull(1) ? null : rd.GetString(1);
                }
            }

            // Se não houver um card em andamento, a resposta pode pertencer a uma recuperação ativa,
            // inclusive quando o envio aconteceu há mais de 24 horas.
            if (!codCardExistente.HasValue || (statusAtual?.Trim().ToUpperInvariant() is "FECHADO" or "CONCLUIDO" or "PERDIDO" or "FINALIZADO"))
            {
                using var cmdTabela = new SqlCommand(
                    "SELECT OBJECT_ID(N'dbo.CRMRecuperacaoLead', N'U')", conn, transaction);
                if (await cmdTabela.ExecuteScalarAsync() is int)
                {
                    using var cmdRecuperacao = new SqlCommand($@"
                        SELECT TOP 1 c.Codigo
                        FROM dbo.CRMC c WITH (UPDLOCK, ROWLOCK)
                        INNER JOIN dbo.CRMRecuperacaoLead r ON r.CodEmp = c.CodEmp AND r.CodCRMC = c.Codigo
                        WHERE c.CodEmp = @CodEmp AND c.Status = 'PERDIDO' AND r.Situacao = 'Aguardando'
                          AND ({LIMPA_WA} IN ({inTel}) OR (NULLIF({LIMPA_WA}, '') IS NULL AND {LIMPA_CEL} IN ({inTel})))
                        ORDER BY r.AlteradoEm DESC, c.Codigo DESC", conn, transaction);
                    cmdRecuperacao.CommandTimeout = 10;
                    cmdRecuperacao.Parameters.AddWithValue("@CodEmp", codEmp);
                    for (int i = 0; i < variantes.Count; i++)
                        cmdRecuperacao.Parameters.AddWithValue(pTel[i], variantes[i]);
                    if (await cmdRecuperacao.ExecuteScalarAsync() is int codigoRecuperacao)
                    {
                        codCardExistente = codigoRecuperacao;
                        emRecuperacao = true;
                    }
                }
            }

            if (codCardExistente.HasValue)
            {
                // Card finalizado (CONCLUIDO/PERDIDO/FINALIZADO/FECHADO) que recebeu mensagem: reabre
                // para voltar ao funil. Mantém o responsável (se não tiver, vai para NOVO).
                var stFinalizado = (statusAtual ?? "").Trim().ToUpperInvariant();
                if (!emRecuperacao && (stFinalizado is "FECHADO" or "CONCLUIDO" or "PERDIDO" or "FINALIZADO"))
                {
                    using var cmdReabre = new SqlCommand(@"
                UPDATE CRMC
                SET Status = 'ABERTO',
                    UsuarioCard = CASE WHEN ISNULL(LTRIM(RTRIM(UsuarioCard)), '') = '' THEN 'NOVO' ELSE UsuarioCard END,
                    Novo = 'S',
                    DataFinalizacao = NULL,
                    DataHoraUltimaGravacao = GETDATE(), UsuarioUltimaGravacao = 'WHATSAPP',
                    CodInstanciaWhatsApp = CASE
                        WHEN @CodInstancia > 0 THEN @CodInstancia
                        ELSE CodInstanciaWhatsApp
                    END
                WHERE Codigo = @Codigo AND CodEmp = @CodEmp", conn, transaction);
                    cmdReabre.Parameters.AddWithValue("@Codigo", codCardExistente.Value);
                    cmdReabre.Parameters.AddWithValue("@CodEmp", codEmp);
                    cmdReabre.Parameters.AddWithValue("@CodInstancia", codInstancia);
                    await cmdReabre.ExecuteNonQueryAsync();
                }
                else
                {
                    using var cmdUpd = new SqlCommand(@"
                UPDATE CRMC
                SET Novo = 'S', DataHoraUltimaGravacao = GETDATE(), UsuarioUltimaGravacao = 'WHATSAPP',
                    CodInstanciaWhatsApp = CASE
                        WHEN CodInstanciaWhatsApp IS NULL AND @CodInstancia > 0 THEN @CodInstancia
                        ELSE CodInstanciaWhatsApp
                    END
                WHERE Codigo = @Codigo AND CodEmp = @CodEmp", conn, transaction);
                    cmdUpd.Parameters.AddWithValue("@Codigo", codCardExistente.Value);
                    cmdUpd.Parameters.AddWithValue("@CodEmp", codEmp);
                    cmdUpd.Parameters.AddWithValue("@CodInstancia", codInstancia);
                    await cmdUpd.ExecuteNonQueryAsync();
                }

                return codCardExistente.Value;
            }

            // Mantém o funil mais recente deste número (buscando por variantes)
            string funilParaUsar = "EP";
            var primeiroContato = false;
            using (var cmdFunil = new SqlCommand($@"
        SELECT TOP 1 Funil
        FROM CRMC
        WHERE CodEmp = @CodEmp
          AND {LIMPA_WA} IN ({inTel})
          AND Funil IS NOT NULL AND Funil <> ''
        ORDER BY Codigo DESC", conn, transaction))
            {
                cmdFunil.Parameters.AddWithValue("@CodEmp", codEmp);
                for (int i = 0; i < variantes.Count; i++)
                    cmdFunil.Parameters.AddWithValue(pTel[i], variantes[i]);

                var r = await cmdFunil.ExecuteScalarAsync();
                // Herda o funil do último card do número, MENOS etapas finais de negociação
                // (Fechamento, Pendente Fechamento, Implantação): um lead antigo que volta a
                // escrever recomeça em "Em Progresso" em vez de cair direto no fim do funil.
                if (r != null && r != DBNull.Value)
                {
                    var funilAnterior = r.ToString()!.Trim().ToUpperInvariant();
                    if (!string.IsNullOrWhiteSpace(funilAnterior) && funilAnterior is not ("FC" or "PF" or "IM"))
                        funilParaUsar = funilAnterior;
                }
            }

            // Contato novo de verdade: o número não está em nenhum card do CRM, em nenhum ticket
            // (lista de contatos do WhatsApp) nem no cadastro de clientes → entra como "Novo Lead"
            const string LIMPA_TEL =
                "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(Telefone,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";
            using (var cmdNovo = new SqlCommand($@"
        SELECT CASE WHEN
               EXISTS (SELECT 1 FROM CRMC
                       WHERE CodEmp = @CodEmp AND ({LIMPA_WA} IN ({inTel}) OR {LIMPA_CEL} IN ({inTel})))
            OR EXISTS (SELECT 1 FROM TicketChamadoC
                       WHERE CodEmp = @CodEmp AND {LIMPA_WA} IN ({inTel}))
            OR EXISTS (SELECT 1 FROM Cliente
                       WHERE CodEmp = @CodEmp AND ({LIMPA_CEL} IN ({inTel}) OR {LIMPA_TEL} IN ({inTel})))
        THEN 1 ELSE 0 END", conn, transaction))
            {
                cmdNovo.Parameters.AddWithValue("@CodEmp", codEmp);
                for (int i = 0; i < variantes.Count; i++)
                    cmdNovo.Parameters.AddWithValue(pTel[i], variantes[i]);

                primeiroContato = Convert.ToInt32(await cmdNovo.ExecuteScalarAsync()) == 0;
                if (primeiroContato)
                    funilParaUsar = "RA";   // Novo Lead
            }

            // Cliente pelo número (todas as variantes)
            int codCliente = 0;
            string nomeCliente = contactName ?? "";
            // 1º) Último card deste número que tenha cliente vinculado (mesma regra do ticket)
            using (var cmdHistCli = new SqlCommand($@"
        SELECT TOP 1 K.CodCliente, COALESCE(NULLIF(LTRIM(RTRIM(CL.Apelido)), ''), CL.Nome, '')
        FROM CRMC K
        INNER JOIN Cliente CL ON CL.Codigo = K.CodCliente AND CL.CodEmp = K.CodEmp
        WHERE K.CodEmp = @CodEmp
          AND ISNULL(K.CodCliente, 0) > 0
          AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(K.TelefoneWhatsApp,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','') IN ({inTel})
          -- ignora cadastros cujo nome é só um número de telefone (criados por engano)
          AND ISNULL(CL.Nome, '') LIKE '%[^0-9 ()+.-]%'
        ORDER BY K.Codigo DESC", conn, transaction))
            {
                cmdHistCli.Parameters.AddWithValue("@CodEmp", codEmp);
                for (int i = 0; i < variantes.Count; i++)
                    cmdHistCli.Parameters.AddWithValue(pTel[i], variantes[i]);

                using var rdH = await cmdHistCli.ExecuteReaderAsync();
                if (await rdH.ReadAsync())
                {
                    codCliente = rdH.GetInt32(0);
                    var nomeHist = rdH.IsDBNull(1) ? "" : rdH.GetString(1);
                    if (!string.IsNullOrWhiteSpace(nomeHist)) nomeCliente = nomeHist;
                }
            }

            // 2º) Não achou no histórico: procura no cadastro de Clientes (sem cadastro-lixo)
            if (codCliente <= 0)
            using (var cmdCliente = new SqlCommand($@"
        SELECT TOP 1 Codigo, ISNULL(Apelido, Nome)
        FROM Cliente
        WHERE CodEmp = @CodEmp
          AND ISNULL(Nome, '') LIKE '%[^0-9 ()+.-]%'
          AND (
               {LIMPA_CEL} IN ({inTel})
            OR REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(Telefone,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','') IN ({inTel})
          )
        ORDER BY Codigo DESC", conn, transaction))
            {
                cmdCliente.Parameters.AddWithValue("@CodEmp", codEmp);
                for (int i = 0; i < variantes.Count; i++)
                    cmdCliente.Parameters.AddWithValue(pTel[i], variantes[i]);

                using var rd = await cmdCliente.ExecuteReaderAsync();
                if (await rd.ReadAsync())
                {
                    codCliente = rd.GetInt32(0);
                    nomeCliente = rd.IsDBNull(1) ? contactName ?? "" : rd.GetString(1);
                }
            }

            using var cmdInsere = new SqlCommand(@"
        DECLARE @NovoCard TABLE (Codigo INT);

        INSERT INTO CRMC
        (
            Descricao, DataHoraUltimaGravacao, UsuarioUltimaGravacao,
            DataCriacao, Funil, CodEmp, Status,
            CodCliente, NomeCliente, TelefoneWhatsApp, Novo,
            Whats, UsuarioCard, CodInstanciaWhatsApp
        )
        OUTPUT INSERTED.Codigo INTO @NovoCard
        VALUES
        (
            @Descricao, GETDATE(), 'WHATSAPP',
            CAST(GETDATE() AS DATE), @Funil, @CodEmp, 'ABERTO',
            @CodCliente, @NomeCliente, @Telefone, 'S',
            'S', 'NOVO', @CodInstancia
        );

        SELECT Codigo FROM @NovoCard;", conn, transaction);

            cmdInsere.Parameters.AddWithValue("@CodEmp", codEmp);
            cmdInsere.Parameters.AddWithValue("@Descricao", nomeCliente);
            cmdInsere.Parameters.AddWithValue("@Funil", funilParaUsar);
            cmdInsere.Parameters.Add("@CodCliente", SqlDbType.Int).Value =
                codCliente > 0 ? codCliente : (object)DBNull.Value;
            cmdInsere.Parameters.AddWithValue("@NomeCliente", nomeCliente);
            cmdInsere.Parameters.AddWithValue("@Telefone", telefone); // canônico
            cmdInsere.Parameters.Add("@CodInstancia", SqlDbType.Int).Value =
                codInstancia > 0 ? codInstancia : (object)DBNull.Value;

            var novoCard = Convert.ToInt32(await cmdInsere.ExecuteScalarAsync());
            if (primeiroContato && codCliente <= 0 && codInstancia > 0)
            {
                using var cmdAgente = new SqlCommand(@"
IF OBJECT_ID(N'dbo.CRMAgenteWhatsApp', N'U') IS NOT NULL
    INSERT INTO dbo.CRMAgenteWhatsApp (CodEmp, CodCRMC, CodInstancia)
    VALUES (@Empresa, @Card, @Instancia);", conn, transaction);
                cmdAgente.Parameters.AddWithValue("@Empresa", codEmp);
                cmdAgente.Parameters.AddWithValue("@Card", novoCard);
                cmdAgente.Parameters.AddWithValue("@Instancia", codInstancia);
                await cmdAgente.ExecuteNonQueryAsync();
            }

            return novoCard;
        }

        private async Task<bool> VerificarSeComercialAsync(int codInstancia)
        {
            if (codInstancia <= 0) return false;
            try
            {
                using var conn = GetConn();
                await conn.OpenAsync();
                using var cmd = new SqlCommand(@"
            SELECT COUNT(1) FROM WhatsAppInstancia
            WHERE Codigo = @Codigo
              AND (UPPER(Nome) LIKE '%COMERCIAL%'
                OR UPPER(Nome) LIKE '%CRMC%'
                OR UPPER(Nome) LIKE '%VENDA%')", conn);
                cmd.Parameters.AddWithValue("@Codigo", codInstancia);
                int count = Convert.ToInt32(await cmd.ExecuteScalarAsync());
                return count > 0;
            }
            catch { return false; }
        }

        // =========================================================
        // INSERE MENSAGEM EM CRMAnotacao
        // Mesma estrutura do InserirMensagemTicketDAsync
        // =========================================================
        private async Task InserirMensagemCRMAnotacaoAsync(
    SqlConnection conn,
    SqlTransaction transaction,
    int codCrmc,
    string anotacao,
    string waid,
    string messageId,
    string messageCustomId,
    DateTime? dataHora,
    string contactName,
    string telefoneWhatsAppBruto,
    byte[]? imagemBytes = null,
    byte[]? audioBytes = null,
    byte[]? videoBytes = null,
    string? mimeType = null,
    string? fileName = null,
    int codInstancia = 0,
    int codEmp = 2,
    bool ehEnviadoPeloCelular = false)
        {
            bool temImagem = imagemBytes != null && imagemBytes.Length > 0;
            bool temAudio = audioBytes != null && audioBytes.Length > 0;
            bool temVideo = videoBytes != null && videoBytes.Length > 0;

            // Vídeo não tem coluna própria no CRMAnotacao: vai na coluna Imagem com nome .mp4
            // (o card mostra o player pelo nome do arquivo, igual à gravação de tela enviada pelo card).
            bool videoNaImagem = false;
            if (!temImagem && temVideo)
            {
                imagemBytes = videoBytes;
                temImagem = true;
                videoNaImagem = true;
            }

            string extArquivo = Path.GetExtension(fileName ?? "").ToLowerInvariant();
            string nomeArquivoFinal =
                videoNaImagem
                    ? (extArquivo is ".mp4" or ".webm" or ".mov" or ".mkv" ? fileName! : "video-whatsapp.mp4")
                    : !string.IsNullOrWhiteSpace(fileName)
                        ? fileName!
                        // Sem nome: só é documento se o tipo for application/*; senão é imagem (como antes)
                        : (mimeType ?? "").ToLowerInvariant() switch
                        {
                            "application/pdf" => "documento.pdf",
                            "application/msword" => "documento.doc",
                            "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => "documento.docx",
                            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => "planilha.xlsx",
                            "application/vnd.ms-excel" => "planilha.xls",
                            "application/zip" => "arquivo.zip",
                            var m when m.StartsWith("application/") => "documento.pdf",
                            _ => "imagem-whatsapp.jpg"
                        };

            string envioCliente = (ehEnviadoPeloCelular ||
    string.Equals(contactName?.Trim(), "WhatsApp", StringComparison.OrdinalIgnoreCase))
    ? "N" : "S";
            string statusWhatsApp = ehEnviadoPeloCelular ? "sent" : "received";

            string usuario = ehEnviadoPeloCelular
    ? "Por Whats"
    : (string.IsNullOrWhiteSpace(contactName) ? "CLIENTE" : contactName.Trim());
            if (usuario.Length > 100) usuario = usuario.Substring(0, 100);

            string telefone = TelefoneBR.Normalizar(telefoneWhatsAppBruto);

            using var cmd = new SqlCommand(@"
IF @WaidWhatsApp <> '' AND EXISTS (SELECT 1 FROM CRMAnotacao
    WHERE CodEmp = @CodEmp AND CodCRMC = @CodCRMC AND WaidWhatsApp = @WaidWhatsApp)
    RETURN;

INSERT INTO CRMAnotacao
(
    CodEmp, CodCRMC, Anotacao, DataHora, Usuario,
    TelefoneWhatsApp,
    WaidWhatsApp, MessageIdWhatsApp, MessageCustomIdWhatsApp,
    WhatsAppEnviado, EnvioCliente, StatusWhatsApp, LidoSuporte,
    Imagem,    NomeImagem,
    Audio,     AudioMimeType, AudioFileName,
    CodInstancia
)
VALUES
(
    @CodEmp, @CodCRMC, @Anotacao, @DataHora, @Usuario,
    @TelefoneWhatsApp,
    @WaidWhatsApp, @MessageIdWhatsApp, @MessageCustomIdWhatsApp,
    @WhatsAppEnviado, @EnvioCliente, @StatusWhatsApp, @LidoSuporte,
    @Imagem,   @NomeImagem,
    @Audio,    @AudioMimeType, @AudioFileName,
    @CodInstancia
)", conn, transaction);

            cmd.Parameters.AddWithValue("@CodEmp", codEmp);
            cmd.Parameters.AddWithValue("@CodCRMC", codCrmc);
            // NVarChar(max): mesmo tipo da coluna — não corta o texto nem perde emojis
            cmd.Parameters.Add("@Anotacao", SqlDbType.NVarChar, -1).Value = anotacao ?? "";
            cmd.Parameters.AddWithValue("@DataHora", dataHora ?? DateTime.Now);
            cmd.Parameters.Add("@Usuario", SqlDbType.VarChar, 100).Value = usuario;
            cmd.Parameters.Add("@TelefoneWhatsApp", SqlDbType.VarChar, 30).Value = telefone;
            cmd.Parameters.AddWithValue("@WaidWhatsApp", waid ?? "");
            cmd.Parameters.AddWithValue("@MessageIdWhatsApp", messageId ?? "");
            cmd.Parameters.AddWithValue("@MessageCustomIdWhatsApp", messageCustomId ?? "");
            cmd.Parameters.Add("@CodInstancia", SqlDbType.Int).Value =
                codInstancia > 0 ? codInstancia : (object)DBNull.Value;

            // Controle de envio
            cmd.Parameters.Add("@WhatsAppEnviado", SqlDbType.Char, 1).Value =
                ehEnviadoPeloCelular ? "S" : (object)DBNull.Value;
            cmd.Parameters.Add("@EnvioCliente", SqlDbType.Char, 1).Value = envioCliente;
            cmd.Parameters.Add("@StatusWhatsApp", SqlDbType.VarChar, 30).Value = statusWhatsApp;
            cmd.Parameters.Add("@LidoSuporte", SqlDbType.Char, 1).Value =
    ehEnviadoPeloCelular ? "S" : "N";

            // Imagem
            cmd.Parameters.Add("@Imagem", SqlDbType.VarBinary, -1).Value =
                temImagem ? (object)imagemBytes! : DBNull.Value;
            cmd.Parameters.Add("@NomeImagem", SqlDbType.VarChar, 255).Value =
                temImagem ? (object)nomeArquivoFinal : DBNull.Value;

            // Áudio
            cmd.Parameters.Add("@Audio", SqlDbType.VarBinary, -1).Value =
                temAudio ? (object)audioBytes! : DBNull.Value;
            // Usa o tipo real do áudio (arquivo .mp3/.m4a também chega); áudio de voz continua ogg/opus
            bool mimeAudioValido = (mimeType ?? "").StartsWith("audio/", StringComparison.OrdinalIgnoreCase);
            cmd.Parameters.Add("@AudioMimeType", SqlDbType.VarChar, 200).Value =
                temAudio ? (mimeAudioValido ? mimeType! : "audio/ogg; codecs=opus") : (object)DBNull.Value;
            cmd.Parameters.Add("@AudioFileName", SqlDbType.VarChar, 255).Value =
                temAudio ? (!string.IsNullOrWhiteSpace(fileName) ? fileName! : "file.ogg") : (object)DBNull.Value;

            await cmd.ExecuteNonQueryAsync();
        }


        /// <summary>
        /// Gera a variação do telefone com/sem o 9 extra após o DDD.
        /// Ex: 5544999990000 → 554499990000 (e vice-versa)
        /// </summary>
        private string GerarTelefoneAlternativo(string telefone)
        {
            if (string.IsNullOrWhiteSpace(telefone) || !telefone.StartsWith("55"))
                return telefone;

            string semDDI = telefone.Substring(2); // remove "55"
            if (semDDI.Length < 10) return telefone;

            string ddd = semDDI.Substring(0, 2);
            string numero = semDDI.Substring(2);

            if (numero.Length == 9 && numero.StartsWith("9"))
            {
                // Tem 9 extra → gera versão sem ele
                return "55" + ddd + numero.Substring(1);
            }
            else if (numero.Length == 8)
            {
                // Não tem 9 → gera versão com ele
                return "55" + ddd + "9" + numero;
            }

            return telefone;
        }

        private async Task<int> BuscarTicketExistenteAsync(
    SqlConnection conn, SqlTransaction transaction, string telefoneBruto, int codEmp)
        {
            var variantes = TelefoneBR.GerarVariantes(telefoneBruto);
            if (variantes.Count == 0) return 0;

            var pTel = variantes.Select((_, i) => "@T" + i).ToList();
            string inTel = string.Join(",", pTel);

            const string LIMPA_TEL =
                "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(TelefoneWhatsApp,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";

            using var cmd = new SqlCommand($@"
        SELECT TOP 1 Codigo
        FROM TicketChamadoC
        WHERE CodEmp = @CodEmp
          AND {LIMPA_TEL} IN ({inTel})
          AND (
                ISNULL(CodSituacao, 1) <> 3
                OR DataHoraUltimaGravacao >= DATEADD(HOUR, -24, GETDATE())
              )
        ORDER BY Codigo DESC", conn, transaction);

            cmd.Parameters.AddWithValue("@CodEmp", codEmp);
            for (int i = 0; i < variantes.Count; i++)
                cmd.Parameters.AddWithValue(pTel[i], variantes[i]);

            var r = await cmd.ExecuteScalarAsync();
            return r == null || r == DBNull.Value ? 0 : Convert.ToInt32(r);
        }

        private async Task<int> BuscarCardComercialExistenteAsync(
    SqlConnection conn, SqlTransaction transaction, string telefoneBruto, int codEmp)
        {
            var variantes = TelefoneBR.GerarVariantes(telefoneBruto);
            if (variantes.Count == 0) return 0;

            var pTel = variantes.Select((_, i) => "@T" + i).ToList();
            string inTel = string.Join(",", pTel);

            const string LIMPA_WA =
                "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(TelefoneWhatsApp,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";
            const string LIMPA_CEL =
                "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(Celular,''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";

            // Prefere o card em andamento; se não houver, usa o card mais recente do número
            // (mesmo CONCLUIDO/PERDIDO) só para registrar no histórico — antes a mensagem
            // enviada pelo celular era descartada. Não reabre o card.
            int codCard = 0;
            bool finalizado = false;

            using (var cmd = new SqlCommand($@"
        SELECT TOP 1 Codigo,
               CASE WHEN UPPER(ISNULL(Status,'')) IN ('FECHADO','CONCLUIDO','PERDIDO','FINALIZADO','CANCELADO') THEN 1 ELSE 0 END AS Finalizado
        FROM CRMC
        WHERE CodEmp = @CodEmp
          AND ({LIMPA_WA} IN ({inTel}) OR {LIMPA_CEL} IN ({inTel}))
        ORDER BY CASE WHEN UPPER(ISNULL(Status,'')) IN ('FECHADO','CONCLUIDO','PERDIDO','FINALIZADO','CANCELADO') THEN 1 ELSE 0 END,
                 Codigo DESC", conn, transaction))
            {
                cmd.Parameters.AddWithValue("@CodEmp", codEmp);
                for (int i = 0; i < variantes.Count; i++)
                    cmd.Parameters.AddWithValue(pTel[i], variantes[i]);

                using var rd = await cmd.ExecuteReaderAsync();
                if (await rd.ReadAsync())
                {
                    codCard = rd.GetInt32(0);
                    finalizado = rd.GetInt32(1) == 1;
                }
            }

            // Card finalizado: atualiza a data da última gravação para que, se o cliente
            // responder em até 24h, a resposta caia (e reabra) neste mesmo card, com o histórico.
            if (codCard > 0 && finalizado)
            {
                using var cmdToque = new SqlCommand(@"
            UPDATE CRMC SET DataHoraUltimaGravacao = GETDATE()
            WHERE Codigo = @Codigo AND CodEmp = @CodEmp", conn, transaction);
                cmdToque.Parameters.AddWithValue("@Codigo", codCard);
                cmdToque.Parameters.AddWithValue("@CodEmp", codEmp);
                await cmdToque.ExecuteNonQueryAsync();
            }

            return codCard;
        }

        // Só aceita a avaliação do chamado mais recente se ele continuar encerrado.
        private static async Task<int> RegistrarPesquisaAsync(SqlConnection conn, SqlTransaction tx,
            int emp, string telefone, string texto, string waid, int instancia, DateTime? recebida)
        {
            if (RespostaPesquisa.Ler(texto,false) == null) return 0;
            var numeros = TelefoneBR.GerarVariantes(telefone);
            if (numeros.Count == 0) return 0;
            var lista = string.Join(",", numeros.Select((_,i)=>"@Tel"+i));
            using var cmd = new SqlCommand($@"
;WITH Ultimo AS (
 SELECT TOP 1 Codigo,CodSituacao,CodEmp FROM TicketChamadoC WITH(UPDLOCK,ROWLOCK)
 WHERE CodEmp=@Emp AND ISNULL(ChatInterno,'N')<>'S' AND
 REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(TelefoneWhatsApp,'(',''),')',''),'-',''),' ',''),'+',''),'.','') IN ({lista})
 ORDER BY Codigo DESC)
SELECT TOP 1 P.Codigo,P.CodTicketChamadoC,ISNULL(P.Modelo,'')
FROM Ultimo C JOIN TicketPesquisaSatisfacao P WITH(UPDLOCK,ROWLOCK)
 ON P.CodTicketChamadoC=C.Codigo AND P.CodEmp=C.CodEmp
 JOIN TicketChamadoD D ON D.Codigo=P.CodMensagemEnvio AND D.CodEmp=P.CodEmp
WHERE C.CodSituacao=3 AND P.Respondido='N' AND P.TelefoneWhatsApp IN ({lista})
 AND (@Inst=0 OR ISNULL(D.CodInstancia,0) IN (0,@Inst))
 AND P.DataEnvio>=DATEADD(HOUR,-48,GETDATE())
 AND P.DataEnvio<=DATEADD(SECOND,1,ISNULL(@Recebida,GETDATE()))
 AND (P.Enviado='S' OR D.StatusWhatsApp IN ('sent','delivered','read') OR NULLIF(D.WaidWhatsApp,'') IS NOT NULL)
ORDER BY P.Codigo DESC",conn,tx);
            for(int i=0;i<numeros.Count;i++) cmd.Parameters.AddWithValue("@Tel"+i,numeros[i]);
            cmd.Parameters.AddWithValue("@Emp",emp);
            cmd.Parameters.AddWithValue("@Inst",instancia);
            cmd.Parameters.Add("@Recebida",SqlDbType.DateTime).Value=(object?)recebida??DBNull.Value;
            int id,ticket;
            bool binaria;
            using(var rd=await cmd.ExecuteReaderAsync())
            {
                if(!await rd.ReadAsync()) return 0;
                id=rd.GetInt32(0);
                ticket=rd.GetInt32(1);
                binaria=rd.GetString(2)=="B";
            }
            var resposta=RespostaPesquisa.Ler(texto,binaria);
            if(resposta==null) return 0;
            using var update = new SqlCommand(@"
UPDATE TicketPesquisaSatisfacao SET Nota=@Nota,Observacao=NULLIF(@Obs,''),WaidResposta=@Waid,
 Respondido='S',Enviado='S',ErroEnvio=NULL,DataResposta=GETDATE()
WHERE Codigo=@Id AND CodEmp=@Emp AND Respondido='N'",conn,tx);
            update.Parameters.AddWithValue("@Id",id);
            update.Parameters.AddWithValue("@Emp",emp);
            update.Parameters.AddWithValue("@Nota",resposta.Value.Nota);
            update.Parameters.AddWithValue("@Obs",resposta.Value.Comentario);
            update.Parameters.AddWithValue("@Waid",waid??"");
            return await update.ExecuteNonQueryAsync()==1 ? ticket : 0;
        }
    }
}
