using Dapper;
using Microsoft.Data.SqlClient;
using EvolutCRM.Models;

namespace EvolutCRM.Services;

/// <summary>
/// Emissão e envio de boletos em lote (tela Boletos Inter → "Emissão e envio automático").
///
/// Quem tem acesso à tela escolhe o período de vencimento e a instância do WhatsApp (Comercial, Suporte…),
/// vê a prévia e clica em Iniciar. O lote fica gravado no banco e quem processa é o servidor
/// (BoletoInterLoteBackgroundService): continua mesmo com a tela fechada e depois de reiniciar o HELP.
///
/// Regras:
///  - 1 título por minuto, só de segunda a sexta, das 08h às 18h (fora disso espera e continua sozinho);
///  - entra só o que está em aberto e ainda não foi enviado: não emitido (emite e envia), PDF pendente
///    (recupera e envia) e PDF salvo não enviado (só envia);
///  - nunca emite de novo: "conferir emissão", boleto do ERP, outro vínculo, já enviado e pago ficam de fora;
///  - cada cliente recebe por WhatsApp ou por e-mail (escolhido na prévia). A escolha fica gravada em
///    dbo.BoletoInterEnvioCliente depois que o boleto sai, e vem marcada nos próximos lotes até alguém trocar;
///    o e-mail digitado na prévia é gravado em Cliente.Email quando o cadastro não tem (se tem, usa o do cadastro);
///  - cliente sem contato para o canal escolhido (sem celular / sem e-mail) fica de fora (não emite boleto que não vai conseguir enviar);
///  - antes de cada título confere de novo a situação dele (pode ter mudado depois da prévia);
///  - usa o mesmo bloqueio por título da tela: nunca emite o mesmo título ao mesmo tempo que alguém;
///  - 3 erros seguidos, instância desconectada ou usuário sem permissão: o lote pausa e mostra o motivo;
///  - um lote em andamento (ou pausado) por empresa;
///  - clientes da lista "não emitir nem enviar" (dbo.BoletoInterLoteExcluido) ficam sempre de fora,
///    em todos os lotes seguintes, até alguém tirar o cliente da lista.
/// Tabelas: dbo.BoletoInterLote e dbo.BoletoInterLoteItem (criadas automaticamente).
/// </summary>
public sealed partial class BoletoInterService
{
    public const int LoteHoraInicio = 8, LoteHoraFim = 18;
    private const int LoteMaxErrosSeguidos = 3, LoteMaxTentativas = 3;
    private static volatile bool _tabelasLoteOk;

    public static bool HorarioDoLote(DateTime agora) =>
        agora.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
        && agora.Hour >= LoteHoraInicio && agora.Hour < LoteHoraFim;

    // ───────────── tela ─────────────

    /// <summary>O que o lote faria com cada título em aberto do período. Não grava nada.</summary>
    public async Task<List<BoletoLotePrevia>> PreverLoteAsync(DateTime inicio, DateTime fim)
    {
        var titulos = await ListarTitulosAsync(inicio, fim, "", "abertos", "todas");
        if (titulos.Count >= 500)
            throw new InvalidOperationException("O período tem 500 títulos ou mais. Diminua o período do vencimento para montar o lote.");
        var hoje = DateTime.Today;
        var naLista = (await ListarClientesForaAsync()).Select(x => x.CodCliente).ToHashSet();
        var canais = await CanaisGravadosAsync();
        var previa = new List<BoletoLotePrevia>();
        foreach (var t in titulos.Where(t => !t.Pago))
        {
            var p = new BoletoLotePrevia { Codigo = t.Codigo, CodCliente = t.CodCliente, Cliente = t.Cliente,
                Valor = t.Valor, Vencimento = t.Vencimento, ClienteNaLista = naLista.Contains(t.CodCliente) };
            (p.Acao, p.Motivo) = t.Etapa switch
            {
                "nao-emitido" => ("EMITIR", ""),
                "pdf-pendente" => ("RECUPERAR", ""),
                "pdf-salvo" => ("ENVIAR", ""),
                "enviado" => ("PULAR", "Já enviado (WhatsApp ou e-mail)"),
                "conferir" => ("PULAR", "Emissão sem confirmação: confira no Inter"),
                "erp" => ("PULAR", "Boleto emitido pelo ERP (formato antigo)"),
                "vinculo" => ("PULAR", "Possui outro vínculo financeiro (PIX ou boleto)"),
                _ => ("PULAR", "Situação não reconhecida")
            };
            if (p.Acao == "EMITIR" && t.Vencimento?.Date < hoje) (p.Acao, p.Motivo) = ("PULAR", "Vencimento já passou");
            if (p.ClienteNaLista && p.Acao != "PULAR") (p.Acao, p.Motivo) = ("PULAR", "Cliente na lista de não emitir/enviar");
            // Contato: a tela decide o canal de cada cliente (sem celular, ainda pode ir por e-mail)
            p.Telefone = CelularWhatsApp(t.Telefone) ?? "";
            p.Email = EmailValido(t.Email) ?? "";
            if (canais.TryGetValue(t.CodCliente, out var canal)) { p.Canal = canal; p.CanalSalvo = true; }
            previa.Add(p);
        }
        return previa;
    }

    /// <summary>Grava o lote e os títulos. Quem processa é o servidor, 1 por minuto.</summary>
    /// <param name="selecionados">Títulos marcados na prévia (null = todos que podem entrar).</param>
    /// <param name="envios">Por cliente: WhatsApp ou e-mail (quem não está aqui usa a escolha gravada / WhatsApp).</param>
    public async Task<int> IniciarLoteAsync(DateTime inicio, DateTime fim, int configuracao, int instancia,
        IReadOnlyCollection<int>? selecionados = null, IReadOnlyCollection<BoletoLoteEnvioCliente>? envios = null)
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasLoteAsync();
        var escolhas = (envios ?? Array.Empty<BoletoLoteEnvioCliente>())
            .GroupBy(e => e.CodCliente).ToDictionary(g => g.Key, g => g.Last());
        // Refaz a prévia aqui (não confia na lista da tela, que pode estar desatualizada)
        var fazer = new List<(BoletoLotePrevia P, string Canal, string Email)>();
        var emailsNovos = new Dictionary<int, string>();
        foreach (var p in (await PreverLoteAsync(inicio, fim))
            .Where(p => p.Acao != "PULAR" && (selecionados is null || selecionados.Contains(p.Codigo))))
        {
            var escolha = escolhas.GetValueOrDefault(p.CodCliente);
            var canal = (escolha?.Canal ?? p.Canal) == "EMAIL" ? "EMAIL" : "WHATSAPP";
            if (canal == "EMAIL")
            {
                // E-mail do cadastro tem preferência; o digitado só vale (e é gravado) se o cadastro não tem
                var email = p.Email.Length > 0 ? p.Email : EmailValido(escolha?.Email)
                    ?? throw new InvalidOperationException($"Informe um e-mail válido para {p.Cliente} ou mude o envio dele para WhatsApp.");
                if (p.Email.Length == 0)
                {
                    if (email.Length > 50)
                        throw new InvalidOperationException($"O e-mail de {p.Cliente} tem mais de 50 caracteres e não cabe no cadastro do cliente.");
                    emailsNovos[p.CodCliente] = email;
                }
                fazer.Add((p, "EMAIL", email));
            }
            else if (p.Telefone.Length > 0)
                fazer.Add((p, "WHATSAPP", ""));
            // WhatsApp sem celular válido: fica de fora (a tela já mostra "sem celular")
        }
        if (fazer.Count == 0) throw new InvalidOperationException("Nenhum título para emitir ou enviar neste período.");
        var porWhats = fazer.Count(x => x.Canal == "WHATSAPP");
        var porEmail = fazer.Count - porWhats;

        await using var conn = Conexao();
        await conn.OpenAsync();
        if (porWhats > 0 && !await InstanciaConectadaAsync(conn, ctx.Empresa, instancia))
            throw new InvalidOperationException("Selecione uma instância do WhatsApp conectada.");
        if (porWhats == 0) instancia = 0;
        if (porEmail > 0 && string.IsNullOrWhiteSpace(configuration["Email:Usuario"]))
            throw new InvalidOperationException("O envio de e-mail do HELP não está configurado (Email:Usuario no appsettings).");
        if (fazer.Any(x => x.P.Acao == "EMITIR"))
        {
            if (configuracao <= 0) throw new InvalidOperationException("Selecione a configuração do Banco Inter para emitir os boletos novos.");
            await LerConfiguracaoAsync(conn, ctx, configuracao, exigirAtivo: true);
        }

        int lote;
        await using (var tx = await conn.BeginTransactionAsync())
        {
            var andamento = await conn.ExecuteScalarAsync<int>("""
                SELECT COUNT(*) FROM dbo.BoletoInterLote WITH (UPDLOCK, HOLDLOCK)
                WHERE CodEmp = @Empresa AND Status IN ('ATIVO', 'PAUSADO');
                """, new { ctx.Empresa }, tx);
            if (andamento > 0)
                throw new InvalidOperationException("Já existe um lote em andamento ou pausado nesta empresa. Continue ou cancele esse lote antes de iniciar outro.");
            lote = await conn.ExecuteScalarAsync<int>("""
                INSERT INTO dbo.BoletoInterLote (CodEmp, NomeEmpresa, Usuario, Configuracao, Instancia, VencInicio, VencFim, Status, ProximoEm)
                OUTPUT INSERTED.Codigo
                VALUES (@Empresa, @NomeEmpresa, @Usuario, @Configuracao, @Instancia, @Inicio, @Fim, 'ATIVO', GETDATE());
                """, new { ctx.Empresa, NomeEmpresa = ctx.NomeEmpresa ?? "", ctx.Usuario, Configuracao = configuracao,
                    Instancia = instancia, Inicio = inicio.Date, Fim = fim.Date }, tx);
            await conn.ExecuteAsync("""
                INSERT INTO dbo.BoletoInterLoteItem (CodLote, Ordem, CodTitulo, Cliente, Acao, Telefone, Canal, Email, Status)
                VALUES (@Lote, @Ordem, @Titulo, @Cliente, @Acao, @Telefone, @Canal, @Email, 'PENDENTE');
                """, fazer.Select((x, i) => new { Lote = lote, Ordem = i + 1, Titulo = x.P.Codigo,
                    Cliente = Corta(x.P.Cliente, 200), x.P.Acao,
                    Telefone = x.Canal == "WHATSAPP" ? x.P.Telefone : "", x.Canal,
                    Email = x.Canal == "EMAIL" ? x.Email : null }), tx);
            // E-mails digitados na prévia: grava no cadastro de quem ainda não tinha
            foreach (var (cliente, email) in emailsNovos)
                await GravarEmailClienteSeVazioAsync(conn, tx, ctx, cliente, email);
            await tx.CommitAsync();
        }
        await LogAsync(ctx, "BOLETO_INTER_LOTE", $"Lote {lote} iniciado; vencimentos {inicio:dd/MM/yyyy} a {fim:dd/MM/yyyy}; "
            + $"{fazer.Count} títulos ({porWhats} por WhatsApp, {porEmail} por e-mail); instância {instancia}.");
        return lote;
    }

    /// <summary>Último lote da empresa (em andamento, pausado ou o último que terminou), com os títulos.</summary>
    public async Task<BoletoLote?> ObterLoteAtualAsync()
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasLoteAsync();
        await using var conn = Conexao();
        var lote = await conn.QuerySingleOrDefaultAsync<BoletoLote>("""
            SELECT TOP (1) l.Codigo, l.Status, ISNULL(l.Motivo, '') Motivo, l.Usuario,
              CASE WHEN l.Instancia = 0 THEN '' ELSE ISNULL(w.Nome, CAST(l.Instancia AS varchar(20))) END Instancia,
              CAST(l.VencInicio AS datetime) Inicio, CAST(l.VencFim AS datetime) Fim, l.CriadoEm, l.ProximoEm
            FROM dbo.BoletoInterLote l
            LEFT JOIN WhatsAppInstancia w ON w.Codigo = l.Instancia AND w.CodEmp = l.CodEmp
            WHERE l.CodEmp = @Empresa
            ORDER BY l.Codigo DESC;
            """, new { ctx.Empresa });
        if (lote is null) return null;
        lote.Itens = (await conn.QueryAsync<BoletoLoteItem>("""
            SELECT CodTitulo, Cliente, Acao, Telefone, ISNULL(Canal, 'WHATSAPP') Canal, ISNULL(Email, '') Email,
              Status, ISNULL(Mensagem, '') Mensagem, ProcessadoEm
            FROM dbo.BoletoInterLoteItem WHERE CodLote = @Lote ORDER BY Ordem;
            """, new { Lote = lote.Codigo })).ToList();
        return lote;
    }

    public async Task PausarLoteAsync(int lote)
    {
        var ctx = await AutorizarAsync();
        await using var conn = Conexao();
        var n = await conn.ExecuteAsync("""
            UPDATE dbo.BoletoInterLote SET Status = 'PAUSADO', Motivo = @Motivo, AtualizadoEm = GETDATE()
            WHERE Codigo = @Lote AND CodEmp = @Empresa AND Status = 'ATIVO';
            """, new { Lote = lote, ctx.Empresa, Motivo = $"Pausado por {ctx.Usuario} em {DateTime.Now:dd/MM/yyyy HH:mm}." });
        if (n != 1) throw new InvalidOperationException("O lote não está mais em andamento. Atualize a tela.");
        await LogAsync(ctx, "BOLETO_INTER_LOTE", $"Lote {lote} pausado.");
    }

    /// <summary>Continua um lote pausado. Quem continua passa a ser o responsável pelos próximos envios.</summary>
    public async Task ContinuarLoteAsync(int lote)
    {
        var ctx = await AutorizarAsync();
        await using var conn = Conexao();
        var instancia = await conn.ExecuteScalarAsync<int?>("""
            SELECT Instancia FROM dbo.BoletoInterLote WHERE Codigo = @Lote AND CodEmp = @Empresa AND Status = 'PAUSADO';
            """, new { Lote = lote, ctx.Empresa })
            ?? throw new InvalidOperationException("O lote não está pausado. Atualize a tela.");
        if (await TemWhatsAppNaFilaAsync(conn, lote) && !await InstanciaConectadaAsync(conn, ctx.Empresa, instancia))
            throw new InvalidOperationException("A instância do WhatsApp deste lote está desconectada. Reconecte antes de continuar.");
        await conn.ExecuteAsync("""
            UPDATE dbo.BoletoInterLote SET Status = 'ATIVO', Motivo = NULL, ErrosSeguidos = 0, ProximoEm = GETDATE(),
              Usuario = @Usuario, NomeEmpresa = @NomeEmpresa, AtualizadoEm = GETDATE()
            WHERE Codigo = @Lote AND CodEmp = @Empresa AND Status = 'PAUSADO';
            """, new { Lote = lote, ctx.Empresa, ctx.Usuario, NomeEmpresa = ctx.NomeEmpresa ?? "" });
        await LogAsync(ctx, "BOLETO_INTER_LOTE", $"Lote {lote} continuado.");
    }

    public async Task CancelarLoteAsync(int lote)
    {
        var ctx = await AutorizarAsync();
        await using var conn = Conexao();
        var n = await conn.ExecuteAsync("""
            UPDATE dbo.BoletoInterLote SET Status = 'CANCELADO', ProximoEm = NULL, AtualizadoEm = GETDATE(),
              Motivo = @Motivo
            WHERE Codigo = @Lote AND CodEmp = @Empresa AND Status IN ('ATIVO', 'PAUSADO');
            """, new { Lote = lote, ctx.Empresa, Motivo = $"Cancelado por {ctx.Usuario} em {DateTime.Now:dd/MM/yyyy HH:mm}." });
        if (n != 1) throw new InvalidOperationException("O lote já terminou ou foi cancelado. Atualize a tela.");
        // O título que estiver no meio do processamento termina normalmente; os da fila não saem mais.
        await conn.ExecuteAsync("""
            UPDATE dbo.BoletoInterLoteItem SET Status = 'CANCELADO', Mensagem = N'Lote cancelado antes deste título.'
            WHERE CodLote = @Lote AND Status IN ('PENDENTE', 'AGUARDANDO_PDF');
            """, new { Lote = lote });
        await LogAsync(ctx, "BOLETO_INTER_LOTE", $"Lote {lote} cancelado.");
    }

    // ───────────── lista de clientes que não entram no automático ─────────────

    public async Task<List<BoletoClienteExcluido>> ListarClientesForaAsync()
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasLoteAsync();
        await using var conn = Conexao();
        return (await conn.QueryAsync<BoletoClienteExcluido>("""
            SELECT e.CodCliente, COALESCE(NULLIF(c.Nome, ''), e.Nome) Nome, e.Usuario, e.CriadoEm
            FROM dbo.BoletoInterLoteExcluido e
            LEFT JOIN Cliente c ON c.Codigo = e.CodCliente AND c.CodEmp = e.CodEmp
            WHERE e.CodEmp = @Empresa
            ORDER BY COALESCE(NULLIF(c.Nome, ''), e.Nome);
            """, new { ctx.Empresa })).ToList();
    }

    /// <summary>Clientes que emitem boleto, para colocar na lista (nome, apelido, código ou CPF/CNPJ).</summary>
    public async Task<List<BoletoClienteBusca>> BuscarClientesAsync(string termo)
    {
        var ctx = await AutorizarAsync();
        termo = (termo ?? "").Trim();
        if (termo.Length < 2) return new();
        var digitos = SomenteNumeros(termo);
        await using var conn = Conexao();
        return (await conn.QueryAsync<BoletoClienteBusca>("""
            SELECT TOP (15) c.Codigo, ISNULL(c.Nome, '') Nome, ISNULL(c.CPF, '') Documento
            FROM Cliente c
            WHERE c.CodEmp = @Empresa AND ISNULL(c.Inativo, 'N') = 'N' AND ISNULL(c.EmiteBoleto, 'N') = 'S'
              AND (c.Nome LIKE @Termo OR c.Apelido LIKE @Termo OR CAST(c.Codigo AS varchar(20)) = @Busca
                OR (LEN(@Digitos) >= 5 AND REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(c.CPF, ''), '.', ''), '-', ''), '/', ''), ' ', '') LIKE @Digitos + '%'))
            ORDER BY CASE WHEN CAST(c.Codigo AS varchar(20)) = @Busca THEN 0 ELSE 1 END, c.Nome;
            """, new { ctx.Empresa, Termo = "%" + termo + "%", Busca = termo, Digitos = digitos })).ToList();
    }

    public async Task AdicionarClienteForaAsync(int codCliente)
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasLoteAsync();
        await using var conn = Conexao();
        var nome = await conn.ExecuteScalarAsync<string?>(
            "SELECT Nome FROM Cliente WHERE Codigo = @Cliente AND CodEmp = @Empresa;", new { Cliente = codCliente, ctx.Empresa })
            ?? throw new InvalidOperationException("Cliente não encontrado na empresa atual.");
        await conn.ExecuteAsync("""
            IF NOT EXISTS (SELECT 1 FROM dbo.BoletoInterLoteExcluido WHERE CodEmp = @Empresa AND CodCliente = @Cliente)
                INSERT INTO dbo.BoletoInterLoteExcluido (CodEmp, CodCliente, Nome, Usuario) VALUES (@Empresa, @Cliente, @Nome, @Usuario);
            """, new { ctx.Empresa, Cliente = codCliente, Nome = Corta(nome, 200), ctx.Usuario });
        await LogAsync(ctx, "BOLETO_INTER_LISTA_FORA", $"Cliente {codCliente} ({Corta(nome, 120)}) colocado na lista de não emitir/enviar automático.");
    }

    public async Task RemoverClienteForaAsync(int codCliente)
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasLoteAsync();
        await using var conn = Conexao();
        var n = await conn.ExecuteAsync("DELETE FROM dbo.BoletoInterLoteExcluido WHERE CodEmp = @Empresa AND CodCliente = @Cliente;",
            new { ctx.Empresa, Cliente = codCliente });
        if (n > 0) await LogAsync(ctx, "BOLETO_INTER_LISTA_FORA", $"Cliente {codCliente} tirado da lista de não emitir/enviar automático.");
    }

    // ───────────── servidor (BoletoInterLoteBackgroundService) ─────────────

    private sealed class LoteExec
    {
        public int Codigo { get; set; }
        public int CodEmp { get; set; }
        public string NomeEmpresa { get; set; } = "";
        public string Usuario { get; set; } = "";
        public int Configuracao { get; set; }
        public int Instancia { get; set; }
    }

    private sealed class ItemExec
    {
        public int Codigo { get; set; }
        public int CodTitulo { get; set; }
        public string Acao { get; set; } = "";
        public string Telefone { get; set; } = "";
        public string Canal { get; set; } = "WHATSAPP";
        public string Email { get; set; } = "";
        public string Status { get; set; } = "";
        public int Tentativas { get; set; }
    }

    /// <param name="Status">Situação final do título no lote.</param>
    /// <param name="UsouMinuto">Falou com o Inter ou com o WhatsApp: o próximo só daqui a 1 minuto.</param>
    /// <param name="Falha">Conta para a pausa automática (erros seguidos).</param>
    private sealed record ResultadoItem(string Status, string Mensagem, bool UsouMinuto, bool Falha);

    /// <summary>Chamado pelo serviço em segundo plano. Processa no máximo 1 título por lote por minuto.</summary>
    internal async Task ProcessarLotesAsync(CancellationToken ct)
    {
        if (!HorarioDoLote(DateTime.Now)) return;
        await GarantirTabelasLoteAsync();
        List<LoteExec> lotes;
        await using (var conn = Conexao())
            lotes = (await conn.QueryAsync<LoteExec>("""
                SELECT Codigo, CodEmp, NomeEmpresa, Usuario, Configuracao, Instancia
                FROM dbo.BoletoInterLote
                WHERE Status = 'ATIVO' AND (ProximoEm IS NULL OR ProximoEm <= GETDATE());
                """)).ToList();
        foreach (var lote in lotes)
        {
            ct.ThrowIfCancellationRequested();
            try { await ProcessarLoteAsync(lote, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { logger.LogError(ex, "Falha ao processar o lote de boletos {Lote}.", lote.Codigo); }
        }
    }

    private async Task ProcessarLoteAsync(LoteExec l, CancellationToken ct)
    {
        // Trava do lote: se houver mais de um processo do HELP no servidor, só um cuida de cada lote.
        await using var trava = Conexao();
        await trava.OpenAsync(ct);
        var recurso = $"HELP:BOLETO_INTER_LOTE:{l.Codigo}";
        var status = await trava.QuerySingleAsync<int>("""
            DECLARE @r int;
            EXEC @r = sys.sp_getapplock @Resource=@Recurso, @LockMode='Exclusive', @LockOwner='Session', @LockTimeout=0;
            SELECT @r;
            """, new { Recurso = recurso });
        if (status < 0) return;
        try
        {
            var ctx = new Contexto(l.CodEmp, l.Usuario, l.NomeEmpresa);
            await using var conn = Conexao();
            await conn.OpenAsync(ct);

            if (!await TemPermissaoFinanceiroAsync(conn, l.CodEmp, l.Usuario))
            {
                await PausarPeloSistemaAsync(conn, ctx, l.Codigo,
                    $"{l.Usuario}, que iniciou o lote, não tem mais permissão no financeiro. Outro usuário pode clicar em Continuar.");
                return;
            }
            if (await TemWhatsAppNaFilaAsync(conn, l.Codigo) && !await InstanciaConectadaAsync(conn, l.CodEmp, l.Instancia))
            {
                await PausarPeloSistemaAsync(conn, ctx, l.Codigo,
                    "A instância do WhatsApp deste lote está desconectada. Reconecte e clique em Continuar.");
                return;
            }
            await TratarInterrompidosAsync(conn, ctx, l.Codigo);

            // Os pulados (pago, já enviado, cadastro incompleto…) não gastam o minuto: segue para o próximo.
            for (int passo = 0; passo < 50; passo++)
            {
                ct.ThrowIfCancellationRequested();
                if (!HorarioDoLote(DateTime.Now)) return;
                var situacao = await conn.ExecuteScalarAsync<string>(
                    "SELECT Status FROM dbo.BoletoInterLote WHERE Codigo = @Lote;", new { Lote = l.Codigo });
                if (situacao != "ATIVO") return;

                var item = await conn.QueryFirstOrDefaultAsync<ItemExec>("""
                    SELECT TOP (1) Codigo, CodTitulo, Acao, Telefone, ISNULL(Canal, 'WHATSAPP') Canal, ISNULL(Email, '') Email,
                      Status, Tentativas
                    FROM dbo.BoletoInterLoteItem
                    WHERE CodLote = @Lote AND Status IN ('PENDENTE', 'AGUARDANDO_PDF')
                    ORDER BY CASE Status WHEN 'PENDENTE' THEN 0 ELSE 1 END, Ordem;
                    """, new { Lote = l.Codigo });
                if (item is null)
                {
                    var fechou = await conn.ExecuteAsync("""
                        UPDATE dbo.BoletoInterLote SET Status = 'CONCLUIDO', ProximoEm = NULL, Motivo = NULL, AtualizadoEm = GETDATE()
                        WHERE Codigo = @Lote AND Status = 'ATIVO';
                        """, new { Lote = l.Codigo });
                    if (fechou == 1) await LogAsync(ctx, "BOLETO_INTER_LOTE", $"Lote {l.Codigo} concluído.");
                    return;
                }

                var reservado = await conn.ExecuteAsync("""
                    UPDATE dbo.BoletoInterLoteItem SET Status = 'PROCESSANDO', Tentativas = Tentativas + 1
                    WHERE Codigo = @Item AND Status = @Status;
                    """, new { Item = item.Codigo, item.Status });
                if (reservado != 1) continue;
                item.Tentativas++;

                var r = await ProcessarItemAsync(ctx, l, item);
                await conn.ExecuteAsync("""
                    UPDATE dbo.BoletoInterLoteItem SET Status = @Status, Mensagem = @Mensagem, ProcessadoEm = GETDATE()
                    WHERE Codigo = @Item;
                    """, new { r.Status, Mensagem = Corta(r.Mensagem, 500), Item = item.Codigo });

                if (r.Falha)
                {
                    var erros = await conn.ExecuteScalarAsync<int>("""
                        UPDATE dbo.BoletoInterLote SET ErrosSeguidos = ErrosSeguidos + 1, AtualizadoEm = GETDATE()
                        OUTPUT INSERTED.ErrosSeguidos WHERE Codigo = @Lote;
                        """, new { Lote = l.Codigo });
                    if (erros >= LoteMaxErrosSeguidos)
                    {
                        await PausarPeloSistemaAsync(conn, ctx, l.Codigo,
                            $"Pausado depois de {erros} erros seguidos. Último (título {item.CodTitulo}): {r.Mensagem} "
                            + "Confira antes de clicar em Continuar.");
                        return;
                    }
                }
                else if (r.Status == "ENVIADO")
                    await conn.ExecuteAsync("UPDATE dbo.BoletoInterLote SET ErrosSeguidos = 0 WHERE Codigo = @Lote;", new { Lote = l.Codigo });

                if (r.UsouMinuto)
                {
                    await conn.ExecuteAsync("""
                        UPDATE dbo.BoletoInterLote SET ProximoEm = DATEADD(MINUTE, 1, GETDATE()), AtualizadoEm = GETDATE()
                        WHERE Codigo = @Lote;
                        """, new { Lote = l.Codigo });
                    return;
                }
            }
        }
        finally
        {
            try { await trava.ExecuteAsync("EXEC sys.sp_releaseapplock @Resource=@Recurso, @LockOwner='Session';", new { Recurso = recurso }); }
            catch (Exception) { SqlConnection.ClearPool(trava); }
        }
    }

    private async Task<ResultadoItem> ProcessarItemAsync(Contexto ctx, LoteExec l, ItemExec item)
    {
        static ResultadoItem Pulado(string motivo) => new("PULADO", motivo, false, false);
        static ResultadoItem Falhou(string motivo) => new("ERRO", motivo, true, true);
        var emitiuAgora = false;
        try
        {
            // Confere de novo: o título pode ter mudado depois da prévia (pago, emitido ou enviado por alguém)
            BoletoInterDados dados;
            bool temPdf;
            await using (var conn = Conexao())
            {
                dados = await LerTituloAsync(conn, ctx, item.CodTitulo);
                if (dados.Pago) return Pulado("Título pago depois da prévia.");
                if (await conn.ExecuteScalarAsync<int>("""
                        SELECT COUNT(*) FROM dbo.BoletoInterLoteExcluido WHERE CodEmp = @Empresa AND CodCliente = @Cliente;
                        """, new { ctx.Empresa, Cliente = dados.CodCliente }) > 0)
                    return Pulado("Cliente colocado na lista de não emitir/enviar.");
                if (await JaEnviadoAsync(conn, ctx.Empresa, item.CodTitulo)) return Pulado("Já tinha sido enviado (WhatsApp ou e-mail).");
                temPdf = await conn.ExecuteScalarAsync<bool>("""
                    SELECT CAST(CASE WHEN DATALENGTH(BoletoPdf) > 0 THEN 1 ELSE 0 END AS bit)
                    FROM dbo.ContaReceber WHERE Codigo = @Titulo AND CodEmp = @Empresa;
                    """, new { Titulo = item.CodTitulo, ctx.Empresa });
            }

            if (!temPdf)
            {
                BoletoInterResultado res;
                var guid = dados.CodigoSolicitacao.Length > 0
                    || (dados.NossoNumero.Trim().Length > 0 && Guid.TryParse(dados.NossoNumero.Trim(), out _));
                if (dados.Estado == "EMISSAO_INCERTA")
                    return Pulado("Emissão sem confirmação: confira no Inter. O lote não emite de novo.");
                if (guid)
                    res = await ComBloqueioAsync(ctx, item.CodTitulo, async c =>
                        await RecuperarInternoAsync(c, ctx, await LerTituloAsync(c, ctx, item.CodTitulo), l.Configuracao, null));
                else if (dados.NossoNumero.Trim().Length > 0 || dados.Estado.Length > 0 || dados.Configuracao > 0 || dados.Pix.Length > 0)
                    return Pulado("Possui outro vínculo financeiro (boleto do ERP ou PIX).");
                else
                {
                    try { ValidarTitulo(dados); }
                    catch (InvalidOperationException ex) { return Pulado(ex.Message); }
                    if (l.Configuracao <= 0) return Falhou("O lote não tem configuração do Banco Inter para emitir boletos novos.");
                    res = await EmitirInternoAsync(ctx, item.CodTitulo, l.Configuracao);
                    emitiuAgora = true;
                }
                if (!res.PdfDisponivel)
                    return item.Tentativas >= LoteMaxTentativas
                        ? Falhou("Cobrança registrada no Inter, mas o PDF não ficou pronto. Use Recuperar PDF e envie pela tela.")
                        : new("AGUARDANDO_PDF", "Cobrança registrada; aguardando o Inter gerar o PDF para enviar.", true, false);
            }

            var porEmail = item.Canal == "EMAIL";
            if (porEmail) await EnviarEmailInternoAsync(ctx, item.CodTitulo, item.Email, l.Codigo);
            else await EnviarWhatsAppInternoAsync(ctx, item.CodTitulo, l.Instancia, item.Telefone, l.Codigo);
            // Saiu: grava por onde este cliente recebe (vem marcado nos próximos lotes)
            await GravarCanalClienteAsync(ctx, dados.CodCliente, porEmail ? "EMAIL" : "WHATSAPP");
            var por = porEmail ? $"por e-mail ({item.Email})" : "por WhatsApp";
            return new("ENVIADO", emitiuAgora ? $"Boleto emitido e enviado {por}."
                : temPdf ? $"PDF enviado {por}." : $"PDF recuperado e enviado {por}.", true, false);
        }
        catch (TituloOcupadoException)
        {
            // Alguém está mexendo neste título pela tela agora: tenta de novo no próximo minuto
            return item.Tentativas >= LoteMaxTentativas
                ? Falhou("Título ocupado por outra operação em todas as tentativas. Confira pela tela.")
                : new("PENDENTE", "Título em uso por outra operação; nova tentativa no próximo minuto.", true, false);
        }
        catch (Exception ex)
        {
            if (ex is not (InvalidOperationException or UnauthorizedAccessException))
                logger.LogWarning(ex, "Lote {Lote}: falha no título {Titulo}.", l.Codigo, item.CodTitulo);
            var motivo = ex is InvalidOperationException or UnauthorizedAccessException ? ex.Message
                : ex is HttpRequestException or TaskCanceledException
                    ? "Sem resposta da integração (Inter, WhatsApp ou e-mail). Confira antes de repetir."
                    : "Erro inesperado: " + ex.Message;
            return Falhou(emitiuAgora ? "Boleto emitido, mas o envio falhou: " + motivo : motivo);
        }
    }

    /// <summary>
    /// Título que ficou "processando" (o HELP reiniciou no meio). Não repete nada às cegas:
    /// se o envio chegou a ser registrado, marca como enviado; senão, deixa para conferir pela tela.
    /// </summary>
    private async Task TratarInterrompidosAsync(SqlConnection conn, Contexto ctx, int lote)
    {
        var presos = (await conn.QueryAsync<ItemExec>("""
            SELECT Codigo, CodTitulo, Acao, Telefone, ISNULL(Canal, 'WHATSAPP') Canal, ISNULL(Email, '') Email, Status, Tentativas
            FROM dbo.BoletoInterLoteItem
            WHERE CodLote = @Lote AND Status = 'PROCESSANDO';
            """, new { Lote = lote })).ToList();
        foreach (var p in presos)
        {
            var enviado = await JaEnviadoAsync(conn, ctx.Empresa, p.CodTitulo);
            await conn.ExecuteAsync("""
                UPDATE dbo.BoletoInterLoteItem SET Status = @Status, Mensagem = @Mensagem, ProcessadoEm = GETDATE()
                WHERE Codigo = @Item AND Status = 'PROCESSANDO';
                """, new { Item = p.Codigo, Status = enviado ? "ENVIADO" : "ERRO",
                    Mensagem = enviado ? "Enviado (confirmado depois de reiniciar o HELP)."
                        : p.Canal == "EMAIL"
                            ? "Interrompido no meio (o HELP reiniciou). Confira o título pela tela: se o PDF estiver salvo e o cliente não recebeu, envie pelo botão E-mail."
                            : "Interrompido no meio (o HELP reiniciou). Confira o título pela tela: se o PDF estiver salvo e o cliente não recebeu, envie pelo botão WhatsApp." });
        }
    }

    private async Task PausarPeloSistemaAsync(SqlConnection conn, Contexto ctx, int lote, string motivo)
    {
        var n = await conn.ExecuteAsync("""
            UPDATE dbo.BoletoInterLote SET Status = 'PAUSADO', Motivo = @Motivo, AtualizadoEm = GETDATE()
            WHERE Codigo = @Lote AND Status = 'ATIVO';
            """, new { Lote = lote, Motivo = Corta(motivo, 500) });
        if (n == 1) await LogAsync(ctx, "BOLETO_INTER_LOTE", Corta($"Lote {lote} pausado automaticamente: {motivo}", 900));
    }

    private static Task<bool> JaEnviadoAsync(SqlConnection conn, int empresa, int titulo) =>
        conn.ExecuteScalarAsync<bool>("""
            SELECT CAST(CASE WHEN EXISTS (
              SELECT 1 FROM ParametrosHelp
              WHERE CodEmp = @Empresa AND Tipo = 'LOG_FINANCEIRO' AND Titulo IN ('BOLETO_INTER_WHATSAPP', 'BOLETO_INTER_EMAIL')
                AND CAST(Detalhe AS nvarchar(400)) LIKE @Prefixo) THEN 1 ELSE 0 END AS bit);
            """, new { Empresa = empresa, Prefixo = $"Título {titulo};%" });

    /// <summary>Ainda tem título para sair por WhatsApp neste lote (só então a instância precisa estar conectada).</summary>
    private static async Task<bool> TemWhatsAppNaFilaAsync(SqlConnection conn, int lote) =>
        await conn.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.BoletoInterLoteItem
            WHERE CodLote = @Lote AND Status IN ('PENDENTE', 'AGUARDANDO_PDF', 'PROCESSANDO')
              AND ISNULL(Canal, 'WHATSAPP') = 'WHATSAPP';
            """, new { Lote = lote }) > 0;

    /// <summary>Por onde cada cliente recebe o boleto (gravado no último envio do lote).</summary>
    private async Task<Dictionary<int, string>> CanaisGravadosAsync()
    {
        var ctx = await AutorizarAsync();
        await GarantirTabelasLoteAsync();
        await using var conn = Conexao();
        return (await conn.QueryAsync<(int CodCliente, string Canal)>(
                "SELECT CodCliente, Canal FROM dbo.BoletoInterEnvioCliente WHERE CodEmp = @Empresa;", new { ctx.Empresa }))
            .ToDictionary(x => x.CodCliente, x => x.Canal == "EMAIL" ? "EMAIL" : "WHATSAPP");
    }

    private async Task GravarCanalClienteAsync(Contexto ctx, int codCliente, string canal)
    {
        if (codCliente <= 0) return;
        try
        {
            await using var conn = Conexao();
            var anterior = await conn.ExecuteScalarAsync<string?>("""
                MERGE dbo.BoletoInterEnvioCliente WITH (HOLDLOCK) AS d
                USING (SELECT @Empresa CodEmp, @Cliente CodCliente) AS s
                  ON d.CodEmp = s.CodEmp AND d.CodCliente = s.CodCliente
                WHEN MATCHED AND d.Canal <> @Canal THEN
                  UPDATE SET Canal = @Canal, Usuario = @Usuario, AtualizadoEm = GETDATE()
                WHEN NOT MATCHED THEN
                  INSERT (CodEmp, CodCliente, Canal, Usuario) VALUES (@Empresa, @Cliente, @Canal, @Usuario)
                OUTPUT ISNULL(deleted.Canal, '');
                """, new { ctx.Empresa, Cliente = codCliente, Canal = canal, ctx.Usuario });
            if (anterior is not null && (anterior.Length > 0 || canal == "EMAIL"))
                await LogAsync(ctx, "BOLETO_INTER_CANAL", $"Cliente {codCliente}: boletos passam a ir por {(canal == "EMAIL" ? "e-mail" : "WhatsApp")}.");
        }
        catch (Exception ex)
        {
            // O boleto já saiu: não marca erro por causa disso
            logger.LogWarning(ex, "Não foi possível gravar o canal de envio do cliente {Cliente}.", codCliente);
        }
    }

    private static async Task<bool> InstanciaConectadaAsync(SqlConnection conn, int empresa, int instancia) =>
        instancia > 0 && await conn.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM WhatsAppInstancia WHERE CodEmp = @Empresa AND Codigo = @Instancia AND Status = 'conectado';
            """, new { Empresa = empresa, Instancia = instancia }) == 1;

    // Mesma regra do AutorizarAsync, mas para a empresa do lote (no servidor não há usuário logado)
    private static async Task<bool> TemPermissaoFinanceiroAsync(SqlConnection conn, int empresa, string usuario) =>
        await conn.ExecuteScalarAsync<int>("""
            SELECT COUNT(DISTINCT UPPER(LTRIM(RTRIM(P.Permissao))))
            FROM Usuario U
            INNER JOIN UsuarioPermissaoCRM P ON P.CodUsuario = U.Codigo AND P.CodEmp = U.CodEmp
            WHERE U.CodEmp = @Empresa AND ISNULL(U.Inativo, 'N') = 'N'
              AND UPPER(LTRIM(RTRIM(U.Usuario))) = UPPER(LTRIM(RTRIM(@Usuario)))
              AND UPPER(LTRIM(RTRIM(P.Permissao))) IN ('ADMIN_ACESSAR', 'ADMIN_ADMINISTRAR_CLIENTES')
              AND ISNULL(P.Ativo, 'N') = 'S';
            """, new { Empresa = empresa, Usuario = usuario ?? "" }) == 2;

    /// <summary>
    /// Celular no formato do WhatsApp (55 + DDD + número, com o 9 conforme o DDD), ou null se não for celular.
    /// Telefone fixo não recebe WhatsApp: o lote pula para não emitir um boleto que não consegue enviar.
    /// </summary>
    internal static string? CelularWhatsApp(string? telefone)
    {
        var n = SomenteNumeros(telefone).TrimStart('0');
        if (n.Length is 10 or 11) n = "55" + n;
        if (!n.StartsWith("55") || n.Length is not (12 or 13)) return null;
        if (!int.TryParse(n.AsSpan(2, 2), out var ddd) || ddd < 11) return null;
        var local = n[4..];
        var celular = local.Length == 9 ? local[0] == '9' : local[0] is >= '6' and <= '9';
        return celular ? EvolutCRM.Helpers.TelefoneBR.Normalizar(n) : null;
    }

    private static string Corta(string? texto, int max) =>
        string.IsNullOrEmpty(texto) ? "" : texto.Length <= max ? texto : texto[..max];

    private async Task GarantirTabelasLoteAsync()
    {
        if (_tabelasLoteOk) return;
        await using var conn = Conexao();
        await conn.ExecuteAsync("""
            IF OBJECT_ID('dbo.BoletoInterLote', 'U') IS NULL
            CREATE TABLE dbo.BoletoInterLote
            (
                Codigo        INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_BoletoInterLote PRIMARY KEY,
                CodEmp        INT           NOT NULL,
                NomeEmpresa   NVARCHAR(200) NOT NULL CONSTRAINT DF_BoletoInterLote_NomeEmp DEFAULT (N''),
                Usuario       NVARCHAR(100) NOT NULL,          -- quem iniciou (ou continuou) o lote
                Configuracao  INT           NOT NULL,          -- BoletoBancario usado para os boletos novos
                Instancia     INT           NOT NULL,          -- WhatsAppInstancia (Comercial, Suporte...)
                VencInicio    DATE          NOT NULL,
                VencFim       DATE          NOT NULL,
                Status        VARCHAR(20)   NOT NULL,          -- ATIVO, PAUSADO, CANCELADO, CONCLUIDO
                Motivo        NVARCHAR(500) NULL,              -- por que pausou / quem cancelou
                ErrosSeguidos INT           NOT NULL CONSTRAINT DF_BoletoInterLote_Erros DEFAULT (0),
                CriadoEm      DATETIME      NOT NULL CONSTRAINT DF_BoletoInterLote_Criado DEFAULT (GETDATE()),
                AtualizadoEm  DATETIME      NOT NULL CONSTRAINT DF_BoletoInterLote_Atual DEFAULT (GETDATE()),
                ProximoEm     DATETIME      NULL               -- quando pode processar o próximo título
            );
            IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = 'IX_BoletoInterLote_Status' AND object_id = OBJECT_ID('dbo.BoletoInterLote'))
                CREATE INDEX IX_BoletoInterLote_Status ON dbo.BoletoInterLote (Status, CodEmp);
            IF OBJECT_ID('dbo.BoletoInterLoteItem', 'U') IS NULL
            CREATE TABLE dbo.BoletoInterLoteItem
            (
                Codigo       INT IDENTITY(1,1) NOT NULL CONSTRAINT PK_BoletoInterLoteItem PRIMARY KEY,
                CodLote      INT           NOT NULL,
                Ordem        INT           NOT NULL,
                CodTitulo    INT           NOT NULL,           -- ContaReceber.Codigo
                Cliente      NVARCHAR(200) NOT NULL,
                Acao         VARCHAR(20)   NOT NULL,           -- EMITIR, RECUPERAR, ENVIAR
                Telefone     VARCHAR(20)   NOT NULL,
                Status       VARCHAR(20)   NOT NULL,           -- PENDENTE, PROCESSANDO, AGUARDANDO_PDF, ENVIADO, PULADO, ERRO, CANCELADO
                Mensagem     NVARCHAR(500) NULL,
                Tentativas   INT           NOT NULL CONSTRAINT DF_BoletoInterLoteItem_Tent DEFAULT (0),
                ProcessadoEm DATETIME      NULL,
                CONSTRAINT UQ_BoletoInterLoteItem UNIQUE (CodLote, CodTitulo)
            );
            IF COL_LENGTH('dbo.BoletoInterLoteItem', 'Canal') IS NULL
                ALTER TABLE dbo.BoletoInterLoteItem ADD Canal VARCHAR(10) NOT NULL
                    CONSTRAINT DF_BoletoInterLoteItem_Canal DEFAULT ('WHATSAPP');   -- WHATSAPP ou EMAIL
            IF COL_LENGTH('dbo.BoletoInterLoteItem', 'Email') IS NULL
                ALTER TABLE dbo.BoletoInterLoteItem ADD Email VARCHAR(100) NULL;
            IF OBJECT_ID('dbo.BoletoInterEnvioCliente', 'U') IS NULL
            CREATE TABLE dbo.BoletoInterEnvioCliente
            (
                CodEmp       INT           NOT NULL,
                CodCliente   INT           NOT NULL,
                Canal        VARCHAR(10)   NOT NULL,           -- WHATSAPP ou EMAIL (gravado quando o boleto sai pelo lote)
                Usuario      NVARCHAR(100) NOT NULL,
                AtualizadoEm DATETIME      NOT NULL CONSTRAINT DF_BoletoInterEnvioCliente_Atual DEFAULT (GETDATE()),
                CONSTRAINT PK_BoletoInterEnvioCliente PRIMARY KEY (CodEmp, CodCliente)
            );
            IF OBJECT_ID('dbo.BoletoInterLoteExcluido', 'U') IS NULL
            CREATE TABLE dbo.BoletoInterLoteExcluido
            (
                CodEmp     INT           NOT NULL,
                CodCliente INT           NOT NULL,
                Nome       NVARCHAR(200) NOT NULL,             -- nome na hora de incluir (se o cadastro sumir)
                Usuario    NVARCHAR(100) NOT NULL,             -- quem colocou na lista
                CriadoEm   DATETIME      NOT NULL CONSTRAINT DF_BoletoInterLoteExcluido_Criado DEFAULT (GETDATE()),
                CONSTRAINT PK_BoletoInterLoteExcluido PRIMARY KEY (CodEmp, CodCliente)
            );
            """);
        _tabelasLoteOk = true;
    }
}
