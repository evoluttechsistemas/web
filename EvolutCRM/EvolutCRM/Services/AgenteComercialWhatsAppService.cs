using Dapper;
using EvolutCRM.Helpers;
using EvolutCRM.Models;
using Microsoft.Data.SqlClient;
using System.Globalization;

namespace EvolutCRM.Services;

public sealed class AgenteComercialWhatsAppService(
    IConfiguration config, UserState usuario, AgenteComercialService agente, AdminService admin,
    ILogger<AgenteComercialWhatsAppService> logger)
{
    public const string Autor = "AGENTE COMERCIAL";
    internal const string FiltroMensagemHumana = """
        ISNULL(H.EnvioCliente, 'N') = 'N'
        AND ISNULL(H.MensagemExcluida, 'N') <> 'S'
        AND ISNULL(H.StatusWhatsApp, '') NOT IN ('interno', 'descartado')
        AND UPPER(ISNULL(H.Usuario, '')) NOT IN
            ('', 'AGENTE COMERCIAL', 'FLUXO', 'IA', 'BOT', 'WHATSAPP', 'CLIENTE', 'SISTEMA', 'EVOLUTTECH', 'NOVO')
        """;

    public sealed record LinhaComercial(int Codigo, string Nome);

    public async Task<bool> EstruturaDisponivelAsync(CancellationToken ct)
    {
        await using var con = NovaConexao();
        return await con.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT OBJECT_ID(N'dbo.CRMAgenteWhatsApp', N'U')", cancellationToken: ct)) is int;
    }

    internal async Task<bool> EnvioAtivoAsync(int empresa, int card, int instancia)
    {
        usuario.SetUser("SISTEMA", empresa, "");
        var perfil = await agente.CarregarAsync();
        if (!perfil.WhatsAppAtivo || perfil.InstanciaWhatsApp != instancia ||
            perfil.AtivacaoWhatsAppUtc is not DateTime ativacao)
            return false;

        await using var con = NovaConexao();
        return await con.ExecuteScalarAsync<int>("""
            SELECT COUNT(1)
            FROM dbo.CRMAgenteWhatsApp A
            JOIN CRMC C ON C.CodEmp = A.CodEmp AND C.Codigo = A.CodCRMC
            WHERE A.CodEmp = @empresa AND A.CodCRMC = @card AND A.CodInstancia = @instancia
              AND A.CriadoUtc >= @ativacao AND A.Situacao IN ('I','E','H') AND C.Status = 'ABERTO'
            """, new { empresa, card, instancia, ativacao }) > 0;
    }

    public async Task<List<LinhaComercial>> ListarLinhasAsync(CancellationToken ct)
    {
        await using var con = NovaConexao();
        return (await con.QueryAsync<LinhaComercial>(new CommandDefinition("""
            SELECT Codigo, Nome
            FROM WhatsAppInstancia
            WHERE CodEmp = @CodEmp
              AND (UPPER(Nome) LIKE '%COMERCIAL%' OR UPPER(Nome) LIKE '%CRMC%' OR UPPER(Nome) LIKE '%VENDA%')
            ORDER BY Nome, Codigo
            """, new { CodEmp = usuario.CurrentCompanyId }, cancellationToken: ct))).AsList();
    }

    internal async Task<List<Atendimento>> ListarPendentesAsync(CancellationToken ct)
    {
        await using var con = NovaConexao();
        var tabela = await con.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT OBJECT_ID(N'dbo.CRMAgenteWhatsApp', N'U')", cancellationToken: ct));
        if (tabela is null)
            return new();

        await ReconciliarPrimeirosContatosAsync(con, ct);

        var sql = $"""
            SELECT TOP 8 A.CodEmp, A.CodCRMC, A.CodInstancia, A.CriadoUtc, A.Situacao, A.Perguntas,
                         A.Etapa, A.Oferta, A.OfertaInstalacao, A.Versao,
                         ISNULL(E.Codigo, 0) AS Entrada,
                         CAST(CASE WHEN EXISTS (
                             SELECT 1 FROM CRMAnotacao H WHERE H.CodEmp = A.CodEmp AND H.CodCRMC = A.CodCRMC
                               AND {FiltroMensagemHumana}
                         ) THEN 1 ELSE 0 END AS BIT) AS EquipeRespondeu
            FROM dbo.CRMAgenteWhatsApp A
            JOIN CRMC C ON C.CodEmp = A.CodEmp AND C.Codigo = A.CodCRMC
            OUTER APPLY (
                SELECT TOP 1 N.Codigo FROM CRMAnotacao N
                WHERE N.CodEmp = A.CodEmp AND N.CodCRMC = A.CodCRMC AND N.CodInstancia = A.CodInstancia
                  AND N.EnvioCliente = 'S' AND ISNULL(N.MensagemExcluida, 'N') <> 'S'
                ORDER BY N.Codigo DESC
            ) E
            WHERE A.Situacao IN ('P','I','E') AND C.Status = 'ABERTO'
              AND ((E.Codigo > A.UltimaEntrada AND NOT EXISTS (
                  SELECT 1 FROM CRMAnotacao F WHERE F.CodEmp = A.CodEmp AND F.CodCRMC = A.CodCRMC
                    AND F.Usuario = '{Autor}' AND ISNULL(F.WhatsAppEnviado, 'N') <> 'S' AND F.WaidWhatsApp IS NULL
                    AND ISNULL(F.StatusWhatsApp, '') NOT IN ('interno', 'descartado', 'failed')
              )) OR EXISTS (
                  SELECT 1 FROM CRMAnotacao H WHERE H.CodEmp = A.CodEmp AND H.CodCRMC = A.CodCRMC
                    AND {FiltroMensagemHumana}
              ))
            ORDER BY E.Codigo, A.CodCRMC
            """;
        return (await con.QueryAsync<Atendimento>(new CommandDefinition(sql, cancellationToken: ct))).AsList();
    }

    private async Task ReconciliarPrimeirosContatosAsync(SqlConnection con, CancellationToken ct)
    {
        const string selecionar = """
            SELECT TOP 20 C.CodEmp, C.Codigo AS CodCRMC, C.CodInstanciaWhatsApp AS CodInstancia,
                          C.TelefoneWhatsApp AS Telefone, A.Codigo AS Entrada, A.DataHora
            FROM CRMC C
            CROSS APPLY (
                SELECT TOP 1 N.Codigo, N.DataHora, N.EnvioCliente, N.CodInstancia,
                             N.StatusWhatsApp, N.WaidWhatsApp, N.MensagemExcluida
                FROM CRMAnotacao N
                WHERE N.CodEmp = C.CodEmp AND N.CodCRMC = C.Codigo
                ORDER BY N.Codigo
            ) A
            WHERE C.Funil = 'RA' AND C.Status = 'ABERTO' AND ISNULL(C.CodCliente, 0) = 0
              AND UPPER(ISNULL(C.UsuarioCard, 'NOVO')) IN ('', 'NOVO')
              AND C.Whats = 'S' AND C.CodInstanciaWhatsApp > 0
              AND C.DataHoraUltimaGravacao >= DATEADD(MINUTE, -15, GETDATE())
              AND A.DataHora >= DATEADD(MINUTE, -15, GETDATE()) AND A.DataHora <= GETDATE()
              AND A.DataHora >= C.DataCriacao AND A.DataHora < DATEADD(DAY, 1, C.DataCriacao)
              AND A.EnvioCliente = 'S' AND A.StatusWhatsApp = 'received'
              AND ISNULL(A.WaidWhatsApp, '') <> '' AND ISNULL(A.MensagemExcluida, 'N') <> 'S'
              AND A.CodInstancia = C.CodInstanciaWhatsApp
              AND NOT EXISTS (SELECT 1 FROM dbo.CRMAgenteWhatsApp T WHERE T.CodEmp = C.CodEmp AND T.CodCRMC = C.Codigo)
            ORDER BY A.Codigo DESC;
            """;

        var candidatos = (await con.QueryAsync<PrimeiroContato>(new CommandDefinition(selecionar, cancellationToken: ct))).AsList();
        foreach (var candidato in candidatos)
        {
            usuario.SetUser("SISTEMA", candidato.CodEmp, "");
            var perfil = await agente.CarregarAsync();
            if (!perfil.WhatsAppAtivo || perfil.InstanciaWhatsApp != candidato.CodInstancia ||
                perfil.AtivacaoWhatsAppUtc is not DateTime ativacao)
                continue;

            var fuso = TimeZoneInfo.FindSystemTimeZoneById("E. South America Standard Time");
            var recebidoUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(candidato.DataHora, DateTimeKind.Unspecified), fuso);
            if (recebidoUtc < ativacao)
                continue;

            var variantes = TelefoneBR.GerarVariantes(candidato.Telefone);
            if (variantes.Count == 0)
                continue;

            await RegistrarFaltanteAsync(con, candidato, variantes, recebidoUtc, ct);
        }
    }

    private static Task RegistrarFaltanteAsync(SqlConnection con, PrimeiroContato candidato,
        List<string> variantes, DateTime recebidoUtc, CancellationToken ct)
    {
        static string Limpar(string coluna) =>
            $"REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL({coluna},''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";

        var sql = $"""
            INSERT dbo.CRMAgenteWhatsApp (CodEmp, CodCRMC, CodInstancia, CriadoUtc)
            SELECT C.CodEmp, C.Codigo, C.CodInstanciaWhatsApp, @RecebidoUtc
            FROM CRMC C WITH (UPDLOCK, HOLDLOCK)
            WHERE C.CodEmp = @CodEmp AND C.Codigo = @CodCRMC
              AND C.Status = 'ABERTO' AND C.Funil = 'RA' AND ISNULL(C.CodCliente, 0) = 0
              AND UPPER(ISNULL(C.UsuarioCard, 'NOVO')) IN ('', 'NOVO')
              AND C.CodInstanciaWhatsApp = @CodInstancia
              AND EXISTS (SELECT 1 FROM CRMAnotacao A
                    WHERE A.CodEmp = C.CodEmp AND A.CodCRMC = C.Codigo AND A.Codigo = @Entrada
                      AND A.EnvioCliente = 'S' AND A.StatusWhatsApp = 'received'
                      AND A.CodInstancia = @CodInstancia AND ISNULL(A.MensagemExcluida, 'N') <> 'S')
              AND NOT EXISTS (SELECT 1 FROM dbo.CRMAgenteWhatsApp T WITH (UPDLOCK, HOLDLOCK)
                    WHERE T.CodEmp = C.CodEmp AND T.CodCRMC = C.Codigo)
              AND NOT EXISTS (SELECT 1 FROM CRMC R
                    WHERE R.CodEmp = C.CodEmp AND R.Codigo <> C.Codigo
                      AND ({Limpar("R.TelefoneWhatsApp")} IN @Variantes OR {Limpar("R.Celular")} IN @Variantes))
              AND NOT EXISTS (SELECT 1 FROM TicketChamadoC T
                    WHERE T.CodEmp = C.CodEmp AND {Limpar("T.TelefoneWhatsApp")} IN @Variantes)
              AND NOT EXISTS (SELECT 1 FROM Cliente P
                    WHERE P.CodEmp = C.CodEmp
                      AND ({Limpar("P.Celular")} IN @Variantes OR {Limpar("P.Telefone")} IN @Variantes))
              AND NOT EXISTS (SELECT 1 FROM CRMAnotacao H
                    WHERE H.CodEmp = C.CodEmp AND H.CodCRMC = C.Codigo AND {FiltroMensagemHumana});
            """;

        return con.ExecuteAsync(new CommandDefinition(sql, new
        {
            candidato.CodEmp, candidato.CodCRMC, candidato.CodInstancia, candidato.Entrada,
            Variantes = variantes, RecebidoUtc = recebidoUtc
        }, cancellationToken: ct));
    }

    internal async Task ProcessarAsync(Atendimento atual, CancellationToken ct)
    {
        usuario.SetUser("SISTEMA", atual.CodEmp, "");
        if (atual.EquipeRespondeu)
        {
            await GravarAsync(atual, "H", null, null, ct, equipeRespondeu: true);
            return;
        }

        var perfil = await agente.CarregarAsync();
        if (!perfil.WhatsAppAtivo || perfil.InstanciaWhatsApp != atual.CodInstancia ||
            perfil.AtivacaoWhatsAppUtc is not DateTime ativacao || atual.CriadoUtc < ativacao)
        {
            await GravarAsync(atual, "X", null, null, ct, descartarPendentes: true);
            return;
        }

        // O primeiro contato deve ser recente. Um lead antigo nunca entra na fila após uma indisponibilidade.
        if (atual.Situacao == "P" && atual.CriadoUtc < DateTime.UtcNow.AddMinutes(-15))
        {
            await GravarAsync(atual, "X", null, null, ct);
            return;
        }

        await using var con = NovaConexao();
        var janelaAberta = await con.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(1) FROM CRMAnotacao
            WHERE CodEmp = @CodEmp AND CodCRMC = @CodCRMC AND Codigo = @Entrada
              AND DataHora >= DATEADD(HOUR, -24, GETDATE())
            """, atual, cancellationToken: ct));
        if (janelaAberta == 0)
        {
            await GravarAsync(atual, "H", null, null, ct, descartarPendentes: true);
            return;
        }

        var jaEnviado = await con.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(1) FROM CRMAnotacao
            WHERE CodEmp = @CodEmp AND CodCRMC = @CodCRMC AND Usuario = @Autor
              AND ISNULL(WhatsAppEnviado, 'N') <> 'S' AND WaidWhatsApp IS NULL
              AND ISNULL(StatusWhatsApp, '') NOT IN ('interno', 'descartado', 'failed')
            """, new { atual.CodEmp, atual.CodCRMC, Autor }, cancellationToken: ct));
        if (jaEnviado > 0)
            return;

        var historico = (await con.QueryAsync<AgenteComercialMensagem>(new CommandDefinition("""
            SELECT TOP 16 CAST(CASE WHEN EnvioCliente = 'S' THEN 1 ELSE 0 END AS BIT) AS DoCliente,
                   ISNULL(Anotacao, '') AS Texto
            FROM CRMAnotacao
            WHERE CodEmp = @CodEmp AND CodCRMC = @CodCRMC AND Codigo <= @Entrada
              AND ISNULL(MensagemExcluida, 'N') <> 'S'
              AND (EnvioCliente = 'S' OR (Usuario = @Autor AND WhatsAppEnviado = 'S'))
            ORDER BY Codigo DESC
            """, new { atual.CodEmp, atual.CodCRMC, atual.Entrada, Autor }, cancellationToken: ct))).Reverse().ToList();

        var fuso = TimeZoneInfo.FindSystemTimeZoneById("E. South America Standard Time");
        var brasilia = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, fuso);
        var recebido = TimeZoneInfo.ConvertTimeFromUtc(atual.CriadoUtc, fuso);
        var horarioAtendimento = atual.Situacao == "P" && perfil.EmExpediente(recebido) ? recebido : brasilia;
        AgenteComercialResposta? resposta = null;
        string? destinatario = null;
        try
        {
            if (historico.Count > 0 && !string.IsNullOrWhiteSpace(historico[^1].Texto))
            {
                resposta = await agente.SimularAsync(perfil, historico, horarioAtendimento, atual.Perguntas, ct,
                    atual.Oferta, atual.OfertaInstalacao);
                if (string.Equals(resposta.Destino, "Suporte", StringComparison.OrdinalIgnoreCase))
                    resposta = resposta with
                    {
                        Mensagem = "Vou encaminhar seu pedido para a equipe verificar o atendimento de suporte.",
                        ProximoPasso = "Encaminhar ao suporte com o relato do cliente."
                    };
            }
            var usuarios = (await admin.ListarUsuariosCrmAsync()).Select(x => x.Usuario).ToArray();
            destinatario = AgenteComercialAgendaService.IdentificarResponsavel(usuarios, perfil);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Triagem comercial encaminhada para atendimento no card {Card}", atual.CodCRMC);
        }

        var passouEquipe = resposta is null || !string.IsNullOrWhiteSpace(resposta.Destino);
        var situacao = passouEquipe
            ? !perfil.EmExpediente(horarioAtendimento) && !string.IsNullOrWhiteSpace(resposta?.Mensagem) ? "E" : "H"
            : "I";
        await GravarAsync(atual, situacao, resposta, passouEquipe ? destinatario : null, ct);
    }

    private async Task GravarAsync(Atendimento atual, string situacao, AgenteComercialResposta? resposta,
        string? destinatario, CancellationToken ct, bool equipeRespondeu = false, bool descartarPendentes = false)
    {
        await using var con = NovaConexao();
        await con.OpenAsync(ct);
        await using var tx = (SqlTransaction)await con.BeginTransactionAsync(ct);
        var assumirEstado = $"""
            UPDATE A SET Situacao = @Situacao, UltimaEntrada = @Entrada, Perguntas = @Perguntas,
                         Etapa = @Etapa, Oferta = @Oferta, OfertaInstalacao = @OfertaInstalacao
            FROM dbo.CRMAgenteWhatsApp A WITH (UPDLOCK, ROWLOCK)
            JOIN CRMC C ON C.CodEmp = A.CodEmp AND C.Codigo = A.CodCRMC
            WHERE A.CodEmp = @CodEmp AND A.CodCRMC = @CodCRMC AND A.Versao = @Versao AND C.Status = 'ABERTO'
              AND (@Encerramento = 1 OR (
                 NOT EXISTS (SELECT 1 FROM CRMAnotacao H WHERE H.CodEmp = A.CodEmp AND H.CodCRMC = A.CodCRMC
                       AND {FiltroMensagemHumana})
                 AND NOT EXISTS (SELECT 1 FROM CRMAnotacao N WHERE N.CodEmp = A.CodEmp AND N.CodCRMC = A.CodCRMC
                       AND N.CodInstancia = A.CodInstancia AND N.EnvioCliente = 'S'
                       AND ISNULL(N.MensagemExcluida, 'N') <> 'S' AND N.Codigo > @Entrada)
              ));
            SELECT @@ROWCOUNT;
            """;

        var mudouEtapa = !string.IsNullOrWhiteSpace(resposta?.EtapaComercial) && resposta.EtapaComercial != atual.Etapa;
        var atualizados = await con.ExecuteScalarAsync<int>(new CommandDefinition(assumirEstado, new
        {
            atual.CodEmp, atual.CodCRMC, atual.Entrada, atual.Versao,
            Situacao = situacao,
            Perguntas = (mudouEtapa ? 0 : atual.Perguntas) + (resposta?.FezPergunta == true ? 1 : 0),
            Etapa = string.IsNullOrWhiteSpace(resposta?.EtapaComercial) ? atual.Etapa : resposta.EtapaComercial,
            Oferta = resposta?.AgendamentoTratado == true ? resposta.HorarioOferecido : atual.Oferta,
            OfertaInstalacao = resposta?.AgendamentoTratado == true ? resposta.OfertaInstalacao : atual.OfertaInstalacao,
            Encerramento = equipeRespondeu || situacao == "X"
        }, tx, cancellationToken: ct));
        if (atualizados == 0) return;

        if (resposta?.HorarioAceito is DateTime horario && !string.IsNullOrWhiteSpace(destinatario) &&
            await ReservarHorarioAsync(con, tx, atual, horario, destinatario, resposta.OfertaInstalacao, ct))
        {
            var data = horario.ToString("dd/MM/yyyy 'às' HH:mm", CultureInfo.GetCultureInfo("pt-BR"));
            var assunto = resposta.OfertaInstalacao ? "A instalação" : "A demonstração por Google Meet";
            resposta = resposta with
            {
                Mensagem = $"{assunto} ficou agendada para *{data}* (horário de Brasília)." +
                    (resposta.OfertaInstalacao ? "" : " Nossa equipe vai enviar o link do Meet por aqui."),
                ProximoPasso = resposta.OfertaInstalacao ? $"Realizar a instalação agendada para {data}."
                    : $"Enviar o link do Google Meet e realizar a demonstração em {data}."
            };
        }

        var nota = (situacao is "E" or "H") && !equipeRespondeu
            ? string.Join("\n", new[] { "Triagem comercial pelo WhatsApp", resposta?.EtapaComercial,
                resposta?.Intencao, resposta?.Segmento, resposta?.Regime, resposta?.Necessidade, resposta?.Plano,
                resposta?.Valor, resposta?.ProximoPasso,
                resposta is null ? "Assumir a conversa e verificar a última mensagem." : null }
                .Where(x => !string.IsNullOrWhiteSpace(x)))
            : null;

        const string sql = """
            IF @Descartar = 1
                UPDATE CRMAnotacao SET StatusWhatsApp = 'descartado'
                WHERE CodEmp = @CodEmp AND CodCRMC = @CodCRMC AND Usuario = @Autor
                  AND ISNULL(WhatsAppEnviado, 'N') <> 'S' AND WaidWhatsApp IS NULL
                  AND ISNULL(StatusWhatsApp, '') IN ('', 'erro_instancia');

            IF @Mensagem IS NOT NULL
                INSERT INTO CRMAnotacao (CodEmp, CodCRMC, DataHora, Anotacao, Usuario, EnvioCliente,
                    LidoSuporte, TelefoneWhatsApp, CodInstancia, MessageCustomIdWhatsApp)
                SELECT @CodEmp, @CodCRMC, GETDATE(), @Mensagem, @Autor, 'N', 'N',
                       TelefoneWhatsApp, @CodInstancia, @IdEnvio
                FROM CRMC WHERE CodEmp = @CodEmp AND Codigo = @CodCRMC;

            IF @Nota IS NOT NULL
            BEGIN
                INSERT INTO CRMAnotacao (CodEmp, CodCRMC, DataHora, Anotacao, Usuario, EnvioCliente,
                    StatusWhatsApp, LidoSuporte)
                VALUES (@CodEmp, @CodCRMC, GETDATE(), @Nota, @Autor, 'N', 'interno', 'N');
                UPDATE CRMC SET Novo = 'S',
                    UsuarioCard = CASE WHEN @Responsavel IS NOT NULL AND UPPER(ISNULL(UsuarioCard, 'NOVO')) IN ('', 'NOVO')
                                      THEN @Responsavel ELSE UsuarioCard END
                WHERE CodEmp = @CodEmp AND Codigo = @CodCRMC;
            END;
            """;
        await con.ExecuteAsync(new CommandDefinition(sql, new
        {
            atual.CodEmp, atual.CodCRMC, atual.CodInstancia,
            Descartar = equipeRespondeu || descartarPendentes,
            Autor,
            Mensagem = string.IsNullOrWhiteSpace(resposta?.Mensagem) ? null : resposta.Mensagem,
            IdEnvio = $"AGENTE_{atual.CodEmp}_{atual.CodCRMC}_{atual.Entrada}",
            Nota = nota,
            Responsavel = destinatario
        }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
    }

    private static async Task<bool> ReservarHorarioAsync(SqlConnection con, SqlTransaction tx, Atendimento atual,
        DateTime horario, string responsavel, bool instalacao, CancellationToken ct)
    {
        if (AgenteComercialAgendaService.FeriadoNacional(horario) is not null ||
            horario != atual.Oferta || horario <= TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow,
            TimeZoneInfo.FindSystemTimeZoneById("E. South America Standard Time")))
            return false;

        // O mesmo intervalo de uma hora usado ao sugerir horários. A consulta é feita dentro da gravação da agenda.
        const string conflitos = """
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM dbo.Agenda A WITH (UPDLOCK, HOLDLOCK)
                WHERE A.CodEmp = @CodEmp AND UPPER(ISNULL(A.UsuarioUltimaGravacao, '')) = UPPER(@Responsavel)
                  AND ISNULL(A.Status, '') NOT IN ('RESOLVIDO', 'EXCLUIDO', 'CANCELADO')
                  AND A.DataAgendamento >= CAST(@De AS DATE) AND A.DataAgendamento < DATEADD(DAY, 1, CAST(@Ate AS DATE))
                  AND DATEADD(SECOND, DATEDIFF(SECOND, CAST('00:00' AS TIME), A.HoraAgendamento),
                      CAST(CAST(A.DataAgendamento AS DATE) AS DATETIME)) > @De
                  AND DATEADD(SECOND, DATEDIFF(SECOND, CAST('00:00' AS TIME), A.HoraAgendamento),
                      CAST(CAST(A.DataAgendamento AS DATE) AS DATETIME)) < @Ate
            ) OR EXISTS (
                SELECT 1 FROM dbo.TicketChamadoD D WITH (UPDLOCK, HOLDLOCK)
                JOIN dbo.TicketChamadoC C WITH (HOLDLOCK) ON C.Codigo = D.CodTicketChamadoC AND C.CodEmp = D.CodEmp
                WHERE D.CodEmp = @CodEmp AND UPPER(ISNULL(C.Usuario, '')) = UPPER(@Responsavel)
                  AND D.NovaAgenda = 'S' AND ISNULL(D.AgendaResolvida, 'N') <> 'S'
                  AND D.DataHoraAgenda > @De AND D.DataHoraAgenda < @Ate
            ) THEN 1 ELSE 0 END;
            """;
        var ocupado = await con.ExecuteScalarAsync<int>(new CommandDefinition(conflitos,
            new { atual.CodEmp, Responsavel = responsavel, De = horario.AddHours(-1), Ate = horario.AddHours(1) },
            tx, cancellationToken: ct));
        if (ocupado != 0) return false;

        var card = await con.QuerySingleAsync<DadosAgenda>(new CommandDefinition("""
            SELECT ISNULL(CodCliente, 0) AS CodCliente,
                   COALESCE(NULLIF(NomeCliente, ''), Descricao, '') AS NomeCliente
            FROM dbo.CRMC WHERE CodEmp = @CodEmp AND Codigo = @CodCRMC
            """, new { atual.CodEmp, atual.CodCRMC }, tx, cancellationToken: ct));
        var assunto = instalacao ? "Instalação para teste" : "Demonstração por Google Meet";
        return await CardService.SalvarAgendaAsync(new AgendaModel
        {
            CodEmp = atual.CodEmp,
            CodCRMC = atual.CodCRMC,
            CodCliente = card.CodCliente,
            NomeCliente = card.NomeCliente,
            Descricao = $"{assunto} · card #{atual.CodCRMC}",
            Usuario = responsavel,
            Origem = "CRM",
            Status = "AGENDADO",
            TipoRepeticao = "UmaVez",
            DataAgendamento = horario.Date,
            HoraAgendamento = horario.TimeOfDay
        }, con, tx);
    }

    private sealed class DadosAgenda
    {
        public int CodCliente { get; set; }
        public string NomeCliente { get; set; } = "";
    }

    private SqlConnection NovaConexao() => new(config.GetConnectionString("Connection"));

    internal sealed class Atendimento
    {
        public int CodEmp { get; set; }
        public int CodCRMC { get; set; }
        public int CodInstancia { get; set; }
        public DateTime CriadoUtc { get; set; }
        public string Situacao { get; set; } = "";
        public int Perguntas { get; set; }
        public string? Etapa { get; set; }
        public DateTime? Oferta { get; set; }
        public bool OfertaInstalacao { get; set; }
        public byte[] Versao { get; set; } = [];
        public int Entrada { get; set; }
        public bool EquipeRespondeu { get; set; }
    }

    private sealed class PrimeiroContato
    {
        public int CodEmp { get; set; }
        public int CodCRMC { get; set; }
        public int CodInstancia { get; set; }
        public string Telefone { get; set; } = "";
        public int Entrada { get; set; }
        public DateTime DataHora { get; set; }
    }
}

public sealed class AgenteComercialWhatsAppWorker(IServiceScopeFactory scopes, ILogger<AgenteComercialWhatsAppWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var servico = scope.ServiceProvider.GetRequiredService<AgenteComercialWhatsAppService>();
                var pendentes = await servico.ListarPendentesAsync(ct);
                foreach (var atual in pendentes)
                {
                    try { await servico.ProcessarAsync(atual, ct); }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogWarning(ex, "Falha ao processar a triagem do card {Card}", atual.CodCRMC);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Falha ao consultar triagens do WhatsApp Comercial");
            }
        }
    }
}
