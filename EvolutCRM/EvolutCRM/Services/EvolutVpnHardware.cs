using Dapper;
using EvolutTech.Comercial;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

// "Ver hardware" do servidor da loja, pelo próprio SQL Server via VPN (só leitura, nada é alterado).
// Usa as visões do SQL Server sobre a máquina: memória, CPU (histórico de ~4 h), discos e velocidade do disco.
// Mesmas permissões da Query (consultar) e o mesmo destino conferido. Não lê dado de cliente.
// Cada parte é lida separada: se uma não existir na versão do SQL da loja, as outras continuam.
public sealed partial class EvolutVpnService
{
    public sealed record PontoCpu(DateTime Momento, int Sql, int Outros);
    public sealed record DiscoServidor(string Unidade, long TotalMb, long LivreMb);
    public sealed record ArquivoBanco(string Banco, string Tipo, string Unidade, double LeituraMediaMs, double GravacaoMediaMs,
        double? LeituraAgoraMs, double? GravacaoAgoraMs, long LeiturasAgora, long GravacoesAgora);
    public sealed class HardwareServidor
    {
        public string Maquina { get; set; } = "";
        public string Windows { get; set; } = "";
        public string Sql { get; set; } = "";
        public int Cpus { get; set; }
        public long MemoriaTotalMb { get; set; }
        public long MemoriaLivreMb { get; set; }
        public long MemoriaSqlMb { get; set; }
        public long? LimiteSqlMb { get; set; }
        public bool MemoriaBaixa { get; set; }
        public List<PontoCpu> Cpu { get; set; } = new();
        public List<DiscoServidor> Discos { get; set; } = new();
        public List<ArquivoBanco> Arquivos { get; set; } = new();
        public TimeSpan? Ligado { get; set; }
        public TimeSpan? SqlLigado { get; set; }
        public DateTime LidoEm { get; set; }
        public List<string> Indisponivel { get; set; } = new();
    }

    private sealed class LinhaIdentidade { public int Ok { get; set; } public string? Maquina { get; set; } public string? Versao { get; set; } public string? Produto { get; set; } public string? Edicao { get; set; } }
    private sealed class LinhaSistema
    {
        public int Cpus { get; set; } public long MsTicks { get; set; } public DateTime SqlIniciou { get; set; } public DateTime Agora { get; set; }
        public long TotalMb { get; set; } public long LivreMb { get; set; } public string? Estado { get; set; } public long SqlMb { get; set; } public long? LimiteMb { get; set; }
    }
    private sealed class LinhaCpu { public DateTime Momento { get; set; } public int Sql { get; set; } public int Ocioso { get; set; } }
    private sealed class LinhaArquivo
    {
        public int Db { get; set; } public int Arq { get; set; } public string Banco { get; set; } = ""; public string Tipo { get; set; } = ""; public string Unidade { get; set; } = "";
        public long Leituras { get; set; } public long Gravacoes { get; set; } public long EsperaLeitura { get; set; } public long EsperaGravacao { get; set; }
    }

    internal async Task<HardwareServidor> HardwareDoServidor(int emp, int cliente, int id, CancellationToken ct, int ticket = 0)
    {
        string usuario = estado.CurrentUser;
        await AutorizarQuery(emp, usuario, QueryComando.Acao.Consultar, ticket, cliente, ct);
        var (a, cifra) = await ResolverQuery(emp, cliente, id, usuario, ct);

        await using var db = BancoLoja.Criar(a.Ip, a.Banco, a.Porta, a.Id, cifra, a.Instancia);
        await ConectarQuery(db, a, ct);
        LogHelper.Log($"[EVOLUTVPN] Hardware lido por {usuario}: dispositivo {id} · cliente {cliente} · empresa {emp}");

        var h = new HardwareServidor { LidoEm = DateTime.UtcNow };
        CommandDefinition Cmd(string sql, object? p = null) => new(sql, p, commandTimeout: 8, cancellationToken: ct);

        // 1) confere se é mesmo o banco/instância configurados e lê a identificação
        var id1 = await db.QuerySingleAsync<LinhaIdentidade>(Cmd("""
            SET LOCK_TIMEOUT 4000;
            SELECT CASE WHEN DB_ID()>4 AND DB_NAME()=@Banco AND @@SERVICENAME=@Instancia THEN 1 ELSE 0 END Ok,
                CONVERT(nvarchar(128),SERVERPROPERTY('MachineName')) Maquina, @@VERSION Versao,
                CONVERT(nvarchar(64),SERVERPROPERTY('ProductVersion')) Produto, CONVERT(nvarchar(128),SERVERPROPERTY('Edition')) Edicao;
            """, new { a.Banco, a.Instancia }));
        if (id1.Ok != 1) throw new Aviso("Banco ou instância diferente da configuração do Help.");
        h.Maquina = id1.Maquina ?? "";
        h.Windows = WindowsDaVersao(id1.Versao);
        h.Sql = $"{PrimeiraLinha(id1.Versao)} · {id1.Edicao}".Trim(' ', '·');

        async Task Parte(string nome, Func<Task> ler)
        {
            try { await ler(); }
            catch (SqlException e) when (e.Number == 300 || e.Number == 297)
            { throw new Aviso("O usuário SQL desta loja não tem permissão para ler os dados da máquina (VIEW SERVER STATE)."); }
            catch (SqlException) when (!ct.IsCancellationRequested) { h.Indisponivel.Add(nome); }
        }

        // 2) memória, processadores e tempo ligado
        await Parte("memória", async () =>
        {
            var s = await db.QuerySingleAsync<LinhaSistema>(Cmd("""
                SELECT i.cpu_count Cpus, i.ms_ticks MsTicks, i.sqlserver_start_time SqlIniciou, GETDATE() Agora,
                    m.total_physical_memory_kb/1024 TotalMb, m.available_physical_memory_kb/1024 LivreMb, m.system_memory_state_desc Estado,
                    p.physical_memory_in_use_kb/1024 SqlMb,
                    (SELECT CONVERT(bigint,value_in_use) FROM sys.configurations WHERE name='max server memory (MB)') LimiteMb
                FROM sys.dm_os_sys_info i CROSS JOIN sys.dm_os_sys_memory m CROSS JOIN sys.dm_os_process_memory p;
                """));
            h.Cpus = s.Cpus;
            h.MemoriaTotalMb = s.TotalMb;
            h.MemoriaLivreMb = s.LivreMb;
            h.MemoriaSqlMb = s.SqlMb;
            h.LimiteSqlMb = s.LimiteMb is null or >= 2147483647 ? null : s.LimiteMb; // sem limite = padrão do SQL
            h.MemoriaBaixa = (s.Estado ?? "").Contains("low", StringComparison.OrdinalIgnoreCase);
            h.Ligado = TimeSpan.FromMilliseconds(s.MsTicks);
            h.SqlLigado = s.Agora - s.SqlIniciou;
        });

        // 3) CPU: uma amostra por minuto, últimas 4 horas (o SQL guarda esse histórico sozinho)
        await Parte("CPU", async () =>
        {
            var pontos = await db.QueryAsync<LinhaCpu>(Cmd("""
                DECLARE @ts bigint=(SELECT ms_ticks FROM sys.dm_os_sys_info);
                SELECT TOP (240) DATEADD(second,-CONVERT(int,(@ts-x.[timestamp])/1000),GETUTCDATE()) Momento,
                    x.r.value('(./Record/SchedulerMonitorEvent/SystemHealth/ProcessUtilization)[1]','int') Sql,
                    x.r.value('(./Record/SchedulerMonitorEvent/SystemHealth/SystemIdle)[1]','int') Ocioso
                FROM (SELECT [timestamp],CONVERT(xml,record) r FROM sys.dm_os_ring_buffers
                      WHERE ring_buffer_type=N'RING_BUFFER_SCHEDULER_MONITOR' AND record LIKE N'%<SystemHealth>%') x
                ORDER BY x.[timestamp] DESC;
                """));
            h.Cpu = pontos.Reverse()
                .Select(p => new PontoCpu(DateTime.SpecifyKind(p.Momento, DateTimeKind.Utc), Math.Clamp(p.Sql, 0, 100), Math.Clamp(100 - p.Sql - p.Ocioso, 0, 100)))
                .ToList();
        });

        // 4) espaço nos discos onde estão os bancos
        await Parte("discos", async () =>
        {
            h.Discos = (await db.QueryAsync<DiscoServidor>(Cmd("""
                SELECT DISTINCT CONVERT(nvarchar(260),v.volume_mount_point) Unidade,
                    CONVERT(bigint,v.total_bytes/1048576) TotalMb, CONVERT(bigint,v.available_bytes/1048576) LivreMb
                FROM sys.master_files f CROSS APPLY sys.dm_os_volume_stats(f.database_id,f.file_id) v;
                """))).OrderBy(d => d.Unidade).ToList();
        });

        // 5) velocidade do disco: média desde que o SQL ligou + agora (duas leituras com 3 s de intervalo)
        await Parte("velocidade do disco", async () =>
        {
            const string sqlArquivos = """
                SELECT f.database_id Db, f.file_id Arq, DB_NAME(f.database_id) Banco,
                    CASE f.type WHEN 1 THEN N'Log' ELSE N'Dados' END Tipo, UPPER(LEFT(f.physical_name,3)) Unidade,
                    s.num_of_reads Leituras, s.num_of_writes Gravacoes, s.io_stall_read_ms EsperaLeitura, s.io_stall_write_ms EsperaGravacao
                FROM sys.dm_io_virtual_file_stats(NULL,NULL) s
                JOIN sys.master_files f ON f.database_id=s.database_id AND f.file_id=s.file_id
                WHERE f.database_id IN (DB_ID(),2);
                """;
            var antes = (await db.QueryAsync<LinhaArquivo>(Cmd(sqlArquivos))).ToList();
            await Task.Delay(3000, ct);
            var depois = (await db.QueryAsync<LinhaArquivo>(Cmd(sqlArquivos))).ToList();
            static double Media(long espera, long qtd) => qtd <= 0 ? 0 : Math.Round((double)espera / qtd, 1);
            h.Arquivos = depois.Select(d =>
            {
                var a0 = antes.FirstOrDefault(x => x.Db == d.Db && x.Arq == d.Arq);
                long lq = a0 == null ? 0 : d.Leituras - a0.Leituras, gq = a0 == null ? 0 : d.Gravacoes - a0.Gravacoes;
                double? la = lq > 0 ? Media(d.EsperaLeitura - a0!.EsperaLeitura, lq) : null;
                double? ga = gq > 0 ? Media(d.EsperaGravacao - a0!.EsperaGravacao, gq) : null;
                return new ArquivoBanco(d.Banco, d.Tipo, d.Unidade, Media(d.EsperaLeitura, d.Leituras), Media(d.EsperaGravacao, d.Gravacoes), la, ga, lq, gq);
            }).OrderBy(x => x.Banco == "tempdb").ThenBy(x => x.Tipo).ToList();
        });

        return h;
    }

    private static string PrimeiraLinha(string? v) => (v ?? "").Split('\n')[0].Trim();

    // @@VERSION termina com "... on Windows Server 2019 Standard 10.0 <X64> (Build 17763: ...)"
    private static string WindowsDaVersao(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return "";
        var i = v.LastIndexOf(" on Windows", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return "";
        var w = v[(i + 4)..].Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
        var p = w.IndexOf(" <", StringComparison.Ordinal);
        if (p > 0) w = w[..p];
        return w.Trim();
    }
}
