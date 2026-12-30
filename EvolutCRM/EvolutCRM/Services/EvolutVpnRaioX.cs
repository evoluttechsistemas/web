using System.Collections.Concurrent;
using Dapper;
using EvolutTech.Comercial;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

// Raio-x do cliente no ticket: um resumo da loja lido pela EvolutVPN no SQL do servidor da loja.
// Só leitura (NOLOCK, prazo curto). Mesmas permissões da Query + vínculo do ticket com o cliente.
// O resultado fica guardado 5 minutos por servidor, para não consultar a loja a cada ticket aberto.
public sealed partial class EvolutVpnService
{
    public sealed class RaioXCliente
    {
        public bool TemVpn { get; set; }
        public bool Online { get; set; }
        public string EstadoVpn { get; set; } = "";
        public DateTime? UltimoSinal { get; set; }
        public Equipamento? Servidor { get; set; }
        public string Aviso { get; set; } = "";
        public int? Versao { get; set; }
        public DateTime? Validade { get; set; }
        public bool Bloqueado { get; set; }
        public DateTime? UltimoBackup { get; set; }
        public string? BackupComputador { get; set; }
        public DateTime? UltimaVenda { get; set; }
        public int VendasHoje { get; set; }
        public bool VendasHojeLimite { get; set; }
        public int? Pendentes { get; set; }
        public DateTime? PendenteMaisAntiga { get; set; }
        public List<VendaPendente> PendentesLista { get; set; } = new();
        public List<CertificadoLoja>? Certificados { get; set; }
        public SefazDisponibilidade.Status? Sefaz { get; set; }
        public DateTime? AgoraLoja { get; set; }
        public DateTime LidoEm { get; set; }
        public List<string> Indisponivel { get; set; } = new();
    }

    public sealed record VendaPendente(int Codigo, DateTime? DataHora, decimal? TotalVenda, int? Terminal, string? Usuario, string? NomeCliente);
    public sealed record CertificadoLoja(int Codigo, string Fantasia, string Tipo, DateTime? Validade);

    private static readonly ConcurrentDictionary<(int Emp, int Id), RaioXCliente> CacheRaioX = new();

    private sealed class LinhaParametros { public int? Versao { get; set; } public DateTime? ValidadeSistema { get; set; } public string? SistemaBloqueado { get; set; } public DateTime? UltimoBackup { get; set; } }
    private sealed class LinhaPendentes { public int Qtd { get; set; } public DateTime? MaisAntiga { get; set; } }

    internal async Task<RaioXCliente> RaioXDoCliente(int emp, int ticket, int cliente, bool forcar, CancellationToken ct)
    {
        string usuario = estado.CurrentUser;
        // permissão da Query (consultar) + o ticket precisa ser deste cliente e visível para o atendente
        await AutorizarQuery(emp, usuario, QueryComando.Acao.Consultar, ticket, cliente, ct);

        var resumo = await DispositivosTicket(emp, ticket, cliente, ct);
        var servidor = resumo.Dispositivos.FirstOrDefault(d => d.Tipo == "Servidor");

        // Estado do cliente (cadastro do HELP) para a SEFAZ — funciona até sem EvolutVPN
        string ufCadastro;
        (DateTime? Data, string? Computador) backup = default;
        await using (var help = Abrir())
        {
            ufCadastro = await help.QueryFirstOrDefaultAsync<string>(new CommandDefinition(
                "SELECT ISNULL(UF,'') FROM dbo.Cliente WITH (NOLOCK) WHERE CodEmp=@emp AND Codigo=@cliente",
                new { emp, cliente }, commandTimeout: 6, cancellationToken: ct)) ?? "";
            // Último backup SINCRONIZADO com o servidor de backup da EvolutTech (mesmo registro da tela
            // Backups dos Clientes e do ticket), e não o backup local do SQL da loja
            try
            {
                backup = await help.QueryFirstOrDefaultAsync<(DateTime? Data, string? Computador)>(new CommandDefinition("""
                    DECLARE @cnpj varchar(20), @cpf varchar(20);
                    SELECT @cnpj=CnpjLimpo, @cpf=CpfLimpo FROM dbo.Cliente WITH (NOLOCK) WHERE Codigo=@cliente AND CodEmp=@emp;
                    SELECT TOP 1 b.DataHoraUltimaSincronizacao, b.Computador
                    FROM dbo.ControleBackupCliente b WITH (NOLOCK)
                    WHERE b.CodEmp=@emp AND (b.CodCliente=CONVERT(varchar(20),@cliente)
                        OR (LEN(b.CnpjLimpo) IN (11,14) AND b.CnpjLimpo IN (ISNULL(@cnpj,'-'),ISNULL(@cpf,'-'))))
                    ORDER BY b.DataHoraUltimaSincronizacao DESC;
                    """, new { emp, cliente }, commandTimeout: 6, cancellationToken: ct));
            }
            catch (SqlException) when (!ct.IsCancellationRequested) { }
        }

        async Task<SefazDisponibilidade.Status?> Sefaz(string uf)
        {
            try { return await SefazDisponibilidade.DaUfAsync(uf, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        }

        if (servidor == null) return new RaioXCliente { TemVpn = false, LidoEm = DateTime.UtcNow, Sefaz = await Sefaz(ufCadastro),
            UltimoBackup = backup.Data, BackupComputador = backup.Computador?.Trim() };

        var estadoVpn = servidor.EstadoVpn(DateTime.UtcNow);
        var r = new RaioXCliente { TemVpn = true, Servidor = servidor, EstadoVpn = estadoVpn, Online = estadoVpn == "Conectado", UltimoSinal = servidor.Handshake, LidoEm = DateTime.UtcNow,
            UltimoBackup = backup.Data, BackupComputador = backup.Computador?.Trim() };
        if (!r.Online) { r.Sefaz = await Sefaz(ufCadastro); return r; }

        var chave = (emp, servidor.Id);
        if (!forcar && CacheRaioX.TryGetValue(chave, out var guardado) && DateTime.UtcNow - guardado.LidoEm < TimeSpan.FromMinutes(5))
        {
            guardado.Servidor = servidor; guardado.EstadoVpn = estadoVpn; guardado.Online = true; guardado.UltimoSinal = servidor.Handshake;
            guardado.Sefaz = await Sefaz(ufCadastro.Length > 0 ? ufCadastro : guardado.Sefaz?.Uf ?? "");
            return guardado;
        }

        DestinoQuery a; byte[]? cifra;
        try { (a, cifra) = await ResolverQuery(emp, cliente, servidor.Id, usuario, ct); }
        catch (Aviso e) { r.Aviso = e.Message; r.Sefaz = await Sefaz(ufCadastro); return r; }

        await using var db = BancoLoja.Criar(a.Ip, a.Banco, a.Porta, a.Id, cifra, a.Instancia);
        try { await ConectarQuery(db, a, ct); }
        catch (Aviso e) { r.Aviso = e.Message; r.Sefaz = await Sefaz(ufCadastro); return r; }

        CommandDefinition Cmd(string sql, object? p = null) => new(sql, p, commandTimeout: 6, cancellationToken: ct);
        var id1 = await db.QuerySingleAsync<(int Ok, DateTime Agora)>(Cmd("""
            SET LOCK_TIMEOUT 3000;
            SELECT CASE WHEN DB_ID()>4 AND DB_NAME()=@Banco AND @@SERVICENAME=@Instancia THEN 1 ELSE 0 END Ok, GETDATE() Agora;
            """, new { a.Banco, a.Instancia }));
        if (id1.Ok != 1) { r.Aviso = "Banco ou instância diferente da configuração do Help."; return r; }
        r.AgoraLoja = id1.Agora;

        async Task Parte(string nome, Func<Task> ler)
        {
            try { await ler(); }
            catch (SqlException) when (!ct.IsCancellationRequested) { r.Indisponivel.Add(nome); }
        }

        // A versão já aparece no cabeçalho do ticket: aqui só validade e bloqueio
        await Parte("sistema", async () =>
        {
            var p = await db.QueryFirstOrDefaultAsync<LinhaParametros>(Cmd("""
                SELECT TOP 1 ValidadeSistema, SistemaBloqueado FROM dbo.Parametros_tb WITH (NOLOCK);
                """));
            if (p == null) return;
            r.Validade = p.ValidadeSistema;
            r.Bloqueado = string.Equals(p.SistemaBloqueado?.Trim(), "S", StringComparison.OrdinalIgnoreCase);
        });

        await Parte("notas pendentes", async () =>
        {
            var p = await db.QuerySingleAsync<LinhaPendentes>(Cmd("""
                SELECT COUNT(*) Qtd, MIN(DataHora) MaisAntiga FROM dbo.VendaC WITH (NOLOCK) WHERE StatusSAT='PENDENTE';
                """));
            r.Pendentes = p.Qtd;
            r.PendenteMaisAntiga = p.MaisAntiga;
            if (p.Qtd > 0)
            {
                // as 30 mais antigas, para o atendente saber exatamente quais vendas são
                try
                {
                    r.PendentesLista = (await db.QueryAsync<VendaPendente>(Cmd("""
                        SELECT TOP 30 Codigo, DataHora, TotalVenda, Terminal, Usuario, NomeCliente FROM dbo.VendaC WITH (NOLOCK)
                        WHERE StatusSAT='PENDENTE' ORDER BY DataHora, Codigo;
                        """))).ToList();
                }
                catch (SqlException e) when (e.Number == 207 && !ct.IsCancellationRequested) // versão sem a coluna Terminal
                {
                    r.PendentesLista = (await db.QueryAsync<VendaPendente>(Cmd("""
                        SELECT TOP 30 Codigo, DataHora, TotalVenda, CONVERT(int,NULL) Terminal, Usuario, NomeCliente FROM dbo.VendaC WITH (NOLOCK)
                        WHERE StatusSAT='PENDENTE' ORDER BY DataHora, Codigo;
                        """))).ToList();
                }
            }
        });

        string ufLoja = "";
        await Parte("certificado digital", async () =>
        {
            // só o tipo e a validade: a senha e o arquivo do certificado nunca são lidos
            var certs = (await db.QueryAsync<(int Codigo, string Fantasia, string Tipo, DateTime? Validade, string Uf)>(Cmd("""
                SELECT TOP 10 e.Codigo, ISNULL(e.Fantasia,'') Fantasia, ISNULL(e.TipoCertificado,'') Tipo, e.ValidadeCertificadoPFX Validade, ISNULL(e.Estado,'') Uf
                FROM dbo.Empresa e WITH (NOLOCK) WHERE ISNULL(e.Inativo,'N')<>'S'
                ORDER BY e.Codigo;
                """))).ToList();
            ufLoja = certs.Select(c => c.Uf.Trim()).FirstOrDefault(u => u.Length == 2) ?? "";
            r.Certificados = certs.Where(c => c.Validade != null || c.Tipo.Trim().Length > 0)
                .Select(c => new CertificadoLoja(c.Codigo, c.Fantasia.Trim(), c.Tipo.Trim().ToUpperInvariant(), c.Validade)).ToList();
        });

        r.Sefaz = await Sefaz(ufCadastro.Length > 0 ? ufCadastro : ufLoja);

        LogHelper.Log($"[EVOLUTVPN] Raio-x lido por {usuario}: ticket {ticket} · cliente {cliente} · dispositivo {servidor.Id}");
        CacheRaioX[chave] = r;
        if (CacheRaioX.Count > 500) foreach (var k in CacheRaioX.Where(x => DateTime.UtcNow - x.Value.LidoEm > TimeSpan.FromMinutes(10)).Select(x => x.Key).ToList()) CacheRaioX.TryRemove(k, out _);
        return r;
    }
}
