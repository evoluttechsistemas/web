using Dapper;
using FluentFTP;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

/// <summary>
/// Lista e baixa os backups que os clientes enviam para o FTP (pasta BackupClientes).
/// Host, porta, usuário e senha ficam no appsettings (BackupFtp) e nunca vão para o navegador.
/// O download passa pelo HELP: o navegador recebe um link assinado e com validade, nunca a senha do FTP.
/// </summary>
public sealed class BackupFtpService(IConfiguration config)
{
    private string Host => (config["BackupFtp:Host"] ?? "").Trim();
    private int Porta => config.GetValue<int?>("BackupFtp:Porta") ?? 21;
    private string Usuario => config["BackupFtp:Usuario"] ?? "";
    private string Senha => config["BackupFtp:Senha"] ?? "";
    private string PastaRaiz => "/" + (config["BackupFtp:Pasta"] ?? "BackupClientes").Trim().Trim('/');

    public bool Configurado => Host.Length > 0 && Usuario.Length > 0 && Senha.Length > 0;

    /// <summary>Ver e baixar, dentro do ticket, os backups do cliente do ticket (quem tem ADMIN_ACESSAR também pode).</summary>
    public const string PermissaoTicket = "BACKUPS_CLIENTE_BAIXAR";

    public static readonly TimeSpan ValidadeLink = TimeSpan.FromHours(2);

    private AsyncFtpClient NovoCliente()
    {
        var c = new AsyncFtpClient(Host, Usuario, Senha, Porta);
        c.Config.ConnectTimeout = 15000;
        c.Config.ReadTimeout = 30000;
        c.Config.DataConnectionConnectTimeout = 15000;
        c.Config.DataConnectionReadTimeout = 120000;
        return c;
    }

    /// <summary>Caminho relativo à pasta de backups, sem "..", sem barra invertida. "" = raiz.</summary>
    public static string NormalizarRelativo(string? caminho)
    {
        var partes = (caminho ?? "").Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (partes.Any(p => p == "." || p == ".."))
            throw new InvalidOperationException("Caminho inválido.");
        return string.Join('/', partes);
    }

    private string Completo(string relativo) =>
        relativo.Length == 0 ? PastaRaiz : PastaRaiz + "/" + relativo;

    public async Task<List<BackupFtpItem>> ListarAsync(string? pasta, CancellationToken ct = default)
    {
        if (!Configurado) throw new InvalidOperationException("FTP de backups não configurado (appsettings: BackupFtp).");
        var rel = NormalizarRelativo(pasta);
        using var ftp = NovoCliente();
        await ftp.Connect(ct);
        var itens = await ftp.GetListing(Completo(rel), FtpListOption.Auto, ct);
        return itens
            .Where(i => i.Type is FtpObjectType.File or FtpObjectType.Directory && i.Name is not ("." or ".."))
            .Select(i => new BackupFtpItem
            {
                Nome = i.Name,
                Caminho = rel.Length == 0 ? i.Name : rel + "/" + i.Name,
                Pasta = i.Type == FtpObjectType.Directory,
                Tamanho = i.Type == FtpObjectType.File ? i.Size : 0,
                Modificado = i.Modified == DateTime.MinValue ? null : i.Modified
            })
            .ToList();
    }

    // ── Link de download assinado ──
    // Assina caminho + validade + usuário: não dá para trocar o arquivo nem reaproveitar o link depois que vence.
    public static string LinkDownload(string caminhoRelativo, string usuario)
    {
        var rel = NormalizarRelativo(caminhoRelativo);
        var exp = DateTimeOffset.UtcNow.Add(ValidadeLink).ToUnixTimeSeconds();
        var u = (usuario ?? "").Trim().ToUpperInvariant();
        var s = AssinaturaHelp.Assinar("backupftp", $"{rel}|{exp}|{u}");
        return $"/api/backups-clientes/download?p={Uri.EscapeDataString(rel)}&e={exp}&u={Uri.EscapeDataString(u)}&s={s}";
    }

    public static bool LinkValido(string? p, long e, string? u, string? s) =>
        !string.IsNullOrWhiteSpace(p) && e >= DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        && AssinaturaHelp.Confere("backupftp", $"{p}|{e}|{(u ?? "").Trim().ToUpperInvariant()}", s);

    /// <summary>Copia o arquivo do FTP direto para a resposta HTTP, sem guardar no servidor do HELP.</summary>
    public async Task BaixarParaAsync(string caminhoRelativo, HttpResponse resposta, CancellationToken ct)
    {
        var rel = NormalizarRelativo(caminhoRelativo);
        if (rel.Length == 0) throw new InvalidOperationException("Informe o arquivo.");
        using var ftp = NovoCliente();
        await ftp.Connect(ct);
        var completo = Completo(rel);
        if (!await ftp.FileExists(completo, ct)) throw new FileNotFoundException("Arquivo não encontrado no FTP.");
        var tamanho = await ftp.GetFileSize(completo, -1, ct);

        var nome = Path.GetFileName(rel);
        resposta.ContentType = "application/octet-stream";
        resposta.Headers.ContentDisposition = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("attachment")
        { FileNameStar = nome, FileName = nome }.ToString();
        if (tamanho > 0) resposta.ContentLength = tamanho;

        await using (var origem = await ftp.OpenRead(completo, FtpDataType.Binary, 0, false, ct))
            await origem.CopyToAsync(resposta.Body, 1024 * 256, ct);
        await ftp.GetReply(ct);
    }

    // ── Backups de um cliente (botão "Backups" do ticket) ──
    // A raiz do FTP é lida uma vez a cada 2 min e reaproveitada por todos os tickets abertos.
    private static readonly SemaphoreSlim _travaRaiz = new(1, 1);
    private static (DateTime Lido, List<BackupFtpItem> Itens)? _cacheRaiz;
    private static readonly TimeSpan ValidadeCacheRaiz = TimeSpan.FromMinutes(2);

    private async Task<List<BackupFtpItem>> RaizAsync(bool forcar, CancellationToken ct)
    {
        var c = _cacheRaiz;
        if (!forcar && c != null && DateTime.UtcNow - c.Value.Lido < ValidadeCacheRaiz) return c.Value.Itens;
        await _travaRaiz.WaitAsync(ct);
        try
        {
            c = _cacheRaiz;
            if (!forcar && c != null && DateTime.UtcNow - c.Value.Lido < ValidadeCacheRaiz) return c.Value.Itens;
            var itens = await ListarAsync("", ct);
            _cacheRaiz = (DateTime.UtcNow, itens);
            return itens;
        }
        finally { _travaRaiz.Release(); }
    }

    // Listagem completa do FTP (com subpastas): só quando o arquivo não está na raiz. Guardada por 10 min.
    private static (DateTime Lido, List<BackupFtpItem> Itens)? _cacheTudo;
    private static readonly TimeSpan ValidadeCacheTudo = TimeSpan.FromMinutes(10);

    private async Task<List<BackupFtpItem>> TudoAsync(bool forcar, CancellationToken ct)
    {
        var c = _cacheTudo;
        if (!forcar && c != null && DateTime.UtcNow - c.Value.Lido < ValidadeCacheTudo) return c.Value.Itens;
        await _travaRaiz.WaitAsync(ct);
        try
        {
            c = _cacheTudo;
            if (!forcar && c != null && DateTime.UtcNow - c.Value.Lido < ValidadeCacheTudo) return c.Value.Itens;
            using var ftp = NovoCliente();
            await ftp.Connect(ct);
            var itens = (await ftp.GetListing(PastaRaiz, FtpListOption.Recursive, ct))
                .Where(i => i.Type == FtpObjectType.File)
                .Select(i => ItemArquivo(i, null))
                .ToList();
            _cacheTudo = (DateTime.UtcNow, itens);
            return itens;
        }
        finally { _travaRaiz.Release(); }
    }

    private BackupFtpItem ItemArquivo(FtpListItem i, string? pastaRel) => new()
    {
        Nome = i.Name,
        Caminho = NormalizarRelativo(i.FullName.StartsWith(PastaRaiz + "/") ? i.FullName[(PastaRaiz.Length + 1)..]
                                     : (pastaRel == null ? i.Name : pastaRel + "/" + i.Name)),
        Tamanho = i.Size,
        Modificado = i.Modified == DateTime.MinValue ? null : i.Modified,
        Pasta = false
    };

    /// <summary>
    /// Arquivos de backup do cliente. O nome do arquivo vem do controle de backups (ControleBackupCliente,
    /// gravado pelo sistema a cada envio: ex. MEGA_MOTOS_1.bkp, _2, _3) e é procurado no FTP: primeiro na raiz,
    /// depois nas subpastas. Também entra o que tiver o CPF/CNPJ do cliente no nome (arquivo ou pasta).
    /// </summary>
    public async Task<BackupsClienteResultado> ListarDoClienteAsync(int codCliente, int codEmp, bool forcar = false, CancellationToken ct = default)
    {
        if (!Configurado) throw new InvalidOperationException("FTP de backups não configurado (appsettings: BackupFtp).");

        await using var conn = new SqlConnection(config.GetConnectionString("Connection"));
        var doc = await conn.QueryFirstOrDefaultAsync<(string? Cnpj, string? Cpf)>("""
            SELECT CnpjLimpo, CpfLimpo FROM Cliente WHERE Codigo = @Codigo AND CodEmp = @CodEmp;
            """, new { Codigo = codCliente, CodEmp = codEmp });
        var documentos = new[] { doc.Cnpj, doc.Cpf }
            .Select(d => new string((d ?? "").Where(char.IsAsciiDigit).ToArray()))
            .Where(d => d.Length is 11 or 14)
            .Distinct()
            .ToList();

        // Controle de backups: nomes dos arquivos enviados e o último envio registrado
        var docsBusca = documentos.Count > 0 ? documentos : new List<string> { "-" };
        var controle = (await conn.QueryAsync<(string Arquivo, DateTime Ultima, string? Computador)>("""
            SELECT TOP 20 b.Arquivo, MAX(b.DataHoraUltimaSincronizacao) AS Ultima,
                   MAX(b.Computador) AS Computador
            FROM ControleBackupCliente b
            WHERE b.CodEmp = @CodEmp AND b.Arquivo IS NOT NULL AND b.Arquivo <> ''
              AND (b.CodCliente = @CodTxt OR b.CnpjLimpo IN @Docs)
            GROUP BY b.Arquivo
            ORDER BY MAX(b.DataHoraUltimaSincronizacao) DESC;
            """, new { CodEmp = codEmp, CodTxt = codCliente.ToString(), Docs = docsBusca })).ToList();
        var ultimo = await conn.QueryFirstOrDefaultAsync<(DateTime? Data, string? Computador, string? Arquivo)>("""
            SELECT TOP 1 b.DataHoraUltimaSincronizacao, b.Computador, b.Arquivo
            FROM ControleBackupCliente b
            WHERE b.CodEmp = @CodEmp AND (b.CodCliente = @CodTxt OR b.CnpjLimpo IN @Docs)
            ORDER BY b.DataHoraUltimaSincronizacao DESC;
            """, new { CodEmp = codEmp, CodTxt = codCliente.ToString(), Docs = docsBusca });

        var r = new BackupsClienteResultado
        {
            Documentos = documentos,
            UltimoRegistro = ultimo.Data,
            ComputadorUltimo = ultimo.Computador?.Trim(),
            ArquivoUltimo = ultimo.Arquivo?.Trim()
        };
        var nomes = new HashSet<string>(controle.Select(x => x.Arquivo.Trim()), StringComparer.OrdinalIgnoreCase);
        var marcas = documentos.Append(codCliente.ToString()).ToList();   // pasta do cliente, se houver
        bool PastaDoCliente(string caminho) =>
            caminho.Split('/').SkipLast(1).Any(p => marcas.Any(m => p.Equals(m, StringComparison.OrdinalIgnoreCase) || (m.Length >= 11 && NomeTemDocumento(p, m))));

        var arquivos = new List<BackupFtpItem>();

        // 1) Raiz: arquivo com o nome do controle, ou arquivo/pasta com o CPF/CNPJ no nome
        var raiz = await RaizAsync(forcar, ct);
        arquivos.AddRange(raiz.Where(i => !i.Pasta && (nomes.Contains(i.Nome) || documentos.Any(d => NomeTemDocumento(i.Nome, d)))));
        var pastas = raiz.Where(i => i.Pasta && (marcas.Any(m => i.Nome.Equals(m, StringComparison.OrdinalIgnoreCase))
                                               || documentos.Any(d => NomeTemDocumento(i.Nome, d)))).Take(5).ToList();
        if (pastas.Count > 0)
        {
            using var ftp = NovoCliente();
            await ftp.Connect(ct);
            foreach (var p in pastas)
                arquivos.AddRange((await ftp.GetListing(Completo(p.Caminho), FtpListOption.Recursive, ct))
                    .Where(x => x.Type == FtpObjectType.File)
                    .Select(x => ItemArquivo(x, p.Caminho)));
        }

        // 2) Não achou na raiz: procura o nome do arquivo nas subpastas
        if (arquivos.Count == 0 && nomes.Count > 0)
        {
            var achados = (await TudoAsync(forcar, ct)).Where(i => nomes.Contains(i.Nome)).ToList();
            // o mesmo nome em mais de um lugar (clientes com nome parecido): fica a pasta do cliente
            foreach (var g in achados.GroupBy(i => i.Nome, StringComparer.OrdinalIgnoreCase))
            {
                var doCliente = g.Where(i => PastaDoCliente(i.Caminho)).ToList();
                arquivos.AddRange(doCliente.Count > 0 ? doCliente : g.Count() == 1 ? g : Enumerable.Empty<BackupFtpItem>());
            }
        }

        r.Arquivos = arquivos
            .GroupBy(a => a.Caminho).Select(g => g.First())
            .OrderByDescending(a => a.Modificado ?? DateTime.MinValue)
            .Take(60)
            .ToList();
        return r;
    }

    public async Task<List<BackupFtpItem>> BuscarPorNomeExatoAsync(string nome, bool forcar, CancellationToken ct = default)
    {
        if (!Configurado) throw new InvalidOperationException("FTP de backups não configurado.");

        nome = nome.Trim();
        if (nome.Length == 0 || nome.Contains('/') || nome.Contains('\\'))
            throw new InvalidOperationException("Informe o nome completo do arquivo, incluindo a extensão.");

        return (await TudoAsync(forcar, ct))
            .Where(x => string.Equals(x.Nome, nome, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Modificado)
            .ToList();
    }

    /// <summary>O CPF/CNPJ aparece no nome (sozinho entre separadores, ou o CNPJ junto com outros números).</summary>
    private static bool NomeTemDocumento(string nome, string documento)
    {
        var blocos = new string(nome.Select(c => char.IsAsciiDigit(c) ? c : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (blocos.Contains(documento)) return true;
        if (documento.Length != 14) return false;
        return new string(nome.Where(char.IsAsciiDigit).ToArray()).Contains(documento);
    }

    /// <summary>CPF/CNPJ (só números) → nome do cliente, para mostrar de quem é cada backup.</summary>
    public async Task<Dictionary<string, string>> ClientesPorDocumentoAsync(int codEmp)
    {
        await using var conn = new SqlConnection(config.GetConnectionString("Connection"));
        var linhas = await conn.QueryAsync<(string? Cnpj, string? Cpf, string? Nome, string? Apelido)>("""
            SELECT CnpjLimpo, CpfLimpo, Nome, Apelido FROM Cliente WHERE CodEmp = @CodEmp;
            """, new { CodEmp = codEmp });
        var mapa = new Dictionary<string, string>();
        foreach (var l in linhas)
        {
            var nome = !string.IsNullOrWhiteSpace(l.Apelido) ? $"{l.Nome?.Trim()} ({l.Apelido.Trim()})" : l.Nome?.Trim() ?? "";
            foreach (var doc in new[] { l.Cnpj, l.Cpf })
            {
                var d = new string((doc ?? "").Where(char.IsAsciiDigit).ToArray());
                if (d.Length is 11 or 14) mapa.TryAdd(d, nome);
            }
        }
        return mapa;
    }
}

public sealed class BackupsClienteResultado
{
    public List<string> Documentos { get; set; } = new();
    /// <summary>Último envio registrado no controle de backups (mesmo que o arquivo não esteja no FTP).</summary>
    public DateTime? UltimoRegistro { get; set; }
    public string? ComputadorUltimo { get; set; }
    public string? ArquivoUltimo { get; set; }
    public List<BackupFtpItem> Arquivos { get; set; } = new();
}

public sealed class BackupFtpItem
{
    public string Nome { get; set; } = "";
    public string Caminho { get; set; } = "";
    public bool Pasta { get; set; }
    public long Tamanho { get; set; }
    public DateTime? Modificado { get; set; }
    public string Cliente { get; set; } = "";
}
