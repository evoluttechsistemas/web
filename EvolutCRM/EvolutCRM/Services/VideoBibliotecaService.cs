using System.Collections.Concurrent;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

/// <summary>
/// Biblioteca de vídeos do HELP: gravações de tela (atalho Ctrl+Shift+G / botão da tela Vídeos) e vídeos
/// guardados a partir dos tickets, para a equipe reaproveitar.
///
/// Arquivos: appsettings "Videos:PastaFisica" (padrão {Uploads:PastaFisica}\videos). Mesmo dentro de /uploads,
/// a pasta NÃO é servida como arquivo estático (Program.cs bloqueia /uploads/videos): vídeo de ticket mostra
/// dados de cliente, então só sai pelo link assinado (/api/videos/{codigo}/arquivo).
///
/// O PC de desenvolvimento usa o mesmo banco: cada registro guarda o computador (Servidor) onde o arquivo
/// está, e a lista só mostra os vídeos do próprio computador.
///
/// FFmpeg (opcional, "Videos:Ffmpeg" ou C:\ffmpeg\bin\ffmpeg.exe ou no PATH): depois de salvo, o vídeo é
/// reorganizado sem perder qualidade (duração certa e avanço/retrocesso funcionando) e ganha miniatura.
/// Sem FFmpeg o vídeo fica como foi gravado.
/// </summary>
public sealed class VideoBibliotecaService
{
    public sealed record VideoItem(int Codigo, string Titulo, string Usuario, DateTime DataHora, int? DuracaoSeg,
        long TamanhoBytes, string Origem, int? CodTicket, string? NomeCliente, bool TemMiniatura);

    public sealed record VideoArquivo(int Codigo, int CodEmp, string Titulo, string Caminho, string Mime, string? Miniatura,
        string Usuario, int? DuracaoSeg);

    // ── Edição (editor da tela / do ticket) ──
    /// <summary>Trecho do vídeo original que entra no resultado, na ordem. Vel = velocidade (0,25 a 4); Mudo = sem som.</summary>
    public sealed record Clipe(double Ini, double Fim, double Vel = 1, bool Mudo = false);
    /// <summary>Área borrada: posição e tamanho relativos (0 a 1) à imagem; tempos no vídeo JÁ editado.</summary>
    public sealed record Borrao(double X, double Y, double W, double H, double Ini, double Fim);
    /// <summary>Texto / destaque desenhado pelo navegador: PNG transparente do tamanho do vídeo, mostrado de Ini a Fim (tempo editado).</summary>
    public sealed record Imagem(string Png, double Ini, double Fim);
    public sealed record Edicao(List<Clipe>? Clipes, List<Borrao>? Borroes, List<Imagem>? Imagens,
        double Volume = 1, double FadeIn = 0, double FadeOut = 0, string? Qualidade = null, bool Copia = false, string? Titulo = null);
    public sealed class EdicaoEstado
    {
        public int Pct;
        public bool Concluida;
        public string? Erro;
        public int Codigo;
        public DateTime Inicio = DateTime.Now;
    }

    /// <summary>O que o editor precisa para desenhar a linha do tempo: miniaturas e forma de onda.</summary>
    public sealed class Analise
    {
        public bool Pronto { get; set; }
        public double Duracao { get; set; }
        public int Largura { get; set; }
        public int Altura { get; set; }
        public bool TemAudio { get; set; }
        public int PontosPorSeg { get; set; }
        public byte[]? Onda { get; set; }
        public int Quadros { get; set; }
        public int Colunas { get; set; }
        public double Intervalo { get; set; }
        public int QuadroL { get; set; }
        public int QuadroA { get; set; }
        public bool TemQuadros { get; set; }
        public string? Erro { get; set; }
    }

    public sealed class Aviso(string mensagem) : Exception(mensagem);

    private sealed class Upload
    {
        public required string Usuario { get; init; }
        public required int CodEmp { get; init; }
        public required string Temp { get; init; }
        public int Proximo;
        public long Bytes;
        public DateTime Ultimo = DateTime.Now;
        public readonly SemaphoreSlim Trava = new(1, 1);
    }

    public const long LimiteBytes = 4L * 1024 * 1024 * 1024;   // 4 GB por vídeo
    public const int LimitePedaco = 64 * 1024 * 1024;           // 64 MB por pedaço enviado

    private readonly string _conn;
    private readonly string _pasta;
    private readonly string? _ffmpegConfig;
    private readonly string _urlPublica;
    private readonly int _diasLinkAssistir;
    private readonly long _limiteWhatsAppBytes;
    private readonly ConcurrentDictionary<string, Upload> _uploads = new();
    private readonly ConcurrentDictionary<int, EdicaoEstado> _edicoes = new();
    private static readonly string Servidor = Environment.MachineName.Length > 60 ? Environment.MachineName[..60] : Environment.MachineName;
    private int _tabelaOk;

    public VideoBibliotecaService(IConfiguration cfg)
    {
        _conn = cfg.GetConnectionString("Connection")!;
        var uploads = cfg["Uploads:PastaFisica"] ?? @"C:\FTP\Site\Help\uploads";
        _pasta = Path.GetFullPath(cfg["Videos:PastaFisica"] ?? Path.Combine(uploads, "videos"));
        _ffmpegConfig = cfg["Videos:Ffmpeg"];
        _urlPublica = (cfg["App:BaseUrl"] ?? "https://help.evoluttech.com").TrimEnd('/');
        _diasLinkAssistir = int.TryParse(cfg["Videos:DiasLinkAssistir"], out var dias) && dias > 0 ? dias : 0;   // 0 = não expira
        _limiteWhatsAppBytes = (long.TryParse(cfg["Videos:LimiteWhatsAppMB"], out var mb) && mb > 0 ? mb : 40) * 1024 * 1024;
        _ = Task.Run(Limpar);
    }

    public string Pasta => _pasta;

    // ───────────────────────── Banco ─────────────────────────

    private async Task<SqlConnection> AbrirAsync()
    {
        var conn = new SqlConnection(_conn);
        await conn.OpenAsync();
        if (Interlocked.CompareExchange(ref _tabelaOk, 1, 0) == 0)
        {
            try
            {
                await using var cmd = new SqlCommand(@"
IF OBJECT_ID('dbo.HelpVideo', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.HelpVideo (
        Codigo            int IDENTITY(1,1) NOT NULL PRIMARY KEY,
        CodEmp            int            NOT NULL,
        Titulo            nvarchar(200)  NOT NULL,
        Arquivo           nvarchar(300)  NOT NULL,   -- relativo à pasta de vídeos
        Miniatura         nvarchar(300)  NULL,
        Mime              varchar(60)    NOT NULL,
        TamanhoBytes      bigint         NOT NULL,
        DuracaoSeg        int            NULL,
        Origem            varchar(10)    NOT NULL,   -- GRAVACAO / TICKET
        CodTicketChamadoC int            NULL,
        CodTicketChamadoD int            NULL,
        CodCliente        int            NULL,
        NomeCliente       nvarchar(150)  NULL,
        Usuario           varchar(50)    NOT NULL,
        DataHora          datetime       NOT NULL,
        Servidor          varchar(60)    NOT NULL,   -- computador onde o arquivo está
        Excluido          bit            NOT NULL CONSTRAINT DF_HelpVideo_Excluido DEFAULT 0,
        ExcluidoPor       varchar(50)    NULL,
        DataExclusao      datetime       NULL
    );
    CREATE INDEX IX_HelpVideo_Lista ON dbo.HelpVideo (CodEmp, Servidor, Excluido, DataHora);
END", conn);
                await cmd.ExecuteNonQueryAsync();
            }
            catch
            {
                Interlocked.Exchange(ref _tabelaOk, 0);
                throw;
            }
        }
        return conn;
    }

    public async Task<(List<VideoItem> Itens, int Total)> ListarAsync(int codEmp, string? busca, string origem,
        string? somenteUsuario, int pagina, int porPagina, int? codCliente = null)
    {
        await using var conn = await AbrirAsync();
        var filtro = new System.Text.StringBuilder("CodEmp=@e AND Servidor=@srv AND Excluido=0");
        var termos = (busca ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(6).ToList();
        for (var i = 0; i < termos.Count; i++)
            filtro.Append($" AND (Titulo LIKE @t{i} OR NomeCliente LIKE @t{i} OR Usuario LIKE @t{i} OR CONVERT(varchar(12),CodTicketChamadoC)=@n{i})");
        if (origem is "GRAVACAO" or "TICKET" or "ARQUIVO") filtro.Append(" AND Origem=@o");
        if (!string.IsNullOrWhiteSpace(somenteUsuario)) filtro.Append(" AND Usuario=@u");
        if (codCliente is > 0) filtro.Append(" AND CodCliente=@cli");

        await using var cmd = new SqlCommand($@"
SELECT COUNT(*) FROM dbo.HelpVideo WHERE {filtro};
SELECT Codigo,Titulo,Usuario,DataHora,DuracaoSeg,TamanhoBytes,Origem,CodTicketChamadoC,NomeCliente,
       CONVERT(bit,CASE WHEN Miniatura IS NULL THEN 0 ELSE 1 END) TemMiniatura
FROM (SELECT *, ROW_NUMBER() OVER (ORDER BY DataHora DESC, Codigo DESC) Lin FROM dbo.HelpVideo WHERE {filtro}) x
WHERE Lin BETWEEN @ini AND @fim
ORDER BY Lin;", conn);
        cmd.Parameters.Add("@e", SqlDbType.Int).Value = codEmp;
        cmd.Parameters.Add("@srv", SqlDbType.VarChar, 60).Value = Servidor;
        for (var i = 0; i < termos.Count; i++)
        {
            cmd.Parameters.Add($"@t{i}", SqlDbType.NVarChar, 120).Value = "%" + termos[i].Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
            cmd.Parameters.Add($"@n{i}", SqlDbType.VarChar, 12).Value = termos[i].TrimStart('#');
        }
        if (origem is "GRAVACAO" or "TICKET" or "ARQUIVO") cmd.Parameters.Add("@o", SqlDbType.VarChar, 10).Value = origem;
        if (!string.IsNullOrWhiteSpace(somenteUsuario)) cmd.Parameters.Add("@u", SqlDbType.VarChar, 50).Value = Corta(somenteUsuario.Trim(), 50);
        if (codCliente is > 0) cmd.Parameters.Add("@cli", SqlDbType.Int).Value = codCliente.Value;
        cmd.Parameters.Add("@ini", SqlDbType.Int).Value = (pagina - 1) * porPagina + 1;
        cmd.Parameters.Add("@fim", SqlDbType.Int).Value = pagina * porPagina;

        await using var rd = await cmd.ExecuteReaderAsync();
        var total = await rd.ReadAsync() ? rd.GetInt32(0) : 0;
        await rd.NextResultAsync();
        var lista = new List<VideoItem>();
        while (await rd.ReadAsync())
            lista.Add(new VideoItem(rd.GetInt32(0), rd.GetString(1), rd.GetString(2), rd.GetDateTime(3),
                rd.IsDBNull(4) ? null : rd.GetInt32(4), rd.GetInt64(5), rd.GetString(6),
                rd.IsDBNull(7) ? null : rd.GetInt32(7), rd.IsDBNull(8) ? null : rd.GetString(8), rd.GetBoolean(9)));
        return (lista, total);
    }

    public async Task<VideoArquivo?> ObterAsync(int codigo)
    {
        await using var conn = await AbrirAsync();
        await using var cmd = new SqlCommand(
            "SELECT Codigo,CodEmp,Titulo,Arquivo,Mime,Miniatura,Usuario,DuracaoSeg FROM dbo.HelpVideo WHERE Codigo=@c AND Excluido=0 AND Servidor=@srv", conn);
        cmd.Parameters.Add("@c", SqlDbType.Int).Value = codigo;
        cmd.Parameters.Add("@srv", SqlDbType.VarChar, 60).Value = Servidor;
        await using var rd = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow);
        if (!await rd.ReadAsync()) return null;
        return new VideoArquivo(rd.GetInt32(0), rd.GetInt32(1), rd.GetString(2), rd.GetString(3), rd.GetString(4),
            rd.IsDBNull(5) ? null : rd.GetString(5), rd.GetString(6), rd.IsDBNull(7) ? null : rd.GetInt32(7));
    }

    /// <summary>Renomeia: só quem gravou ou admin.</summary>
    public async Task RenomearAsync(int codigo, int codEmp, string titulo, string usuario, bool admin)
    {
        titulo = LimparTitulo(titulo);
        if (titulo.Length == 0) throw new Aviso("Informe o título do vídeo.");
        await using var conn = await AbrirAsync();
        await using var cmd = new SqlCommand(
            "UPDATE dbo.HelpVideo SET Titulo=@t WHERE Codigo=@c AND CodEmp=@e AND Excluido=0 AND (@adm=1 OR Usuario=@u)", conn);
        cmd.Parameters.Add("@t", SqlDbType.NVarChar, 200).Value = titulo;
        cmd.Parameters.Add("@c", SqlDbType.Int).Value = codigo;
        cmd.Parameters.Add("@e", SqlDbType.Int).Value = codEmp;
        cmd.Parameters.Add("@adm", SqlDbType.Bit).Value = admin;
        cmd.Parameters.Add("@u", SqlDbType.VarChar, 50).Value = Corta(usuario.Trim(), 50);
        if (await cmd.ExecuteNonQueryAsync() == 0) throw new Aviso("Só quem gravou o vídeo (ou um administrador) pode alterar.");
    }

    /// <summary>
    /// Exclui (só quem gravou ou admin). O arquivo vai para a pasta _excluidos e é apagado de vez depois de
    /// 30 dias, então uma exclusão errada ainda tem volta pelo servidor.
    /// </summary>
    public async Task ExcluirAsync(int codigo, int codEmp, string usuario, bool admin)
    {
        var v = await ObterAsync(codigo);
        if (v is null || v.CodEmp != codEmp) throw new Aviso("Vídeo não encontrado.");
        await using (var conn = await AbrirAsync())
        await using (var cmd = new SqlCommand(@"
UPDATE dbo.HelpVideo SET Excluido=1, ExcluidoPor=@u, DataExclusao=GETDATE()
WHERE Codigo=@c AND CodEmp=@e AND Excluido=0 AND (@adm=1 OR Usuario=@u)", conn))
        {
            cmd.Parameters.Add("@c", SqlDbType.Int).Value = codigo;
            cmd.Parameters.Add("@e", SqlDbType.Int).Value = codEmp;
            cmd.Parameters.Add("@adm", SqlDbType.Bit).Value = admin;
            cmd.Parameters.Add("@u", SqlDbType.VarChar, 50).Value = Corta(usuario.Trim(), 50);
            if (await cmd.ExecuteNonQueryAsync() == 0) throw new Aviso("Só quem gravou o vídeo (ou um administrador) pode excluir.");
        }
        try
        {
            var lixeira = Path.Combine(_pasta, "_excluidos");
            Directory.CreateDirectory(lixeira);
            var arqVideo = CaminhoFisico(v.Caminho);
            foreach (var fis in new[] { arqVideo, CaminhoFisico(v.Miniatura), arqVideo + ".quadros.jpg", arqVideo + ".analise.json" })
            {
                if (fis != null && File.Exists(fis))
                    File.Move(fis, Path.Combine(lixeira, $"{codigo}_{Path.GetFileName(fis)}"), overwrite: true);
            }
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[VIDEOS] Vídeo {codigo} excluído, mas o arquivo não foi movido: {ex.Message}");
        }
        LogHelper.Log($"[VIDEOS] {usuario} excluiu o vídeo {codigo} ({v.Titulo})");
    }

    // ───────────────────────── Gravação enviada em pedaços ─────────────────────────

    public string IniciarUpload(string usuario, int codEmp)
    {
        var id = Guid.NewGuid().ToString("N");
        var temp = Path.Combine(_pasta, "_temp");
        Directory.CreateDirectory(temp);
        var arq = Path.Combine(temp, id + ".part");
        File.WriteAllBytes(arq, []);
        _uploads[id] = new Upload { Usuario = usuario, CodEmp = codEmp, Temp = arq };
        return id;
    }

    private Upload ObterUpload(string id, string usuario, int codEmp)
    {
        if (!_uploads.TryGetValue(id ?? "", out var up) || up.Usuario != usuario || up.CodEmp != codEmp)
            throw new Aviso("Gravação não encontrada (o HELP pode ter sido reiniciado durante a gravação).");
        return up;
    }

    /// <summary>Acrescenta um pedaço. Pedaço repetido (reenvio) é ignorado; fora de ordem é recusado.</summary>
    public async Task GravarPedacoAsync(string id, string usuario, int codEmp, int numero, Stream corpo, long? tamanho, CancellationToken ct)
    {
        var up = ObterUpload(id, usuario, codEmp);
        if (tamanho > LimitePedaco) throw new Aviso("Pedaço da gravação grande demais.");
        await up.Trava.WaitAsync(ct);
        try
        {
            if (numero < up.Proximo) return;
            if (numero > up.Proximo) throw new Aviso($"Pedaço {numero} fora de ordem (esperado {up.Proximo}).");
            await using var fs = new FileStream(up.Temp, FileMode.Append, FileAccess.Write, FileShare.None, 81920, true);
            var antes = fs.Length;
            var buffer = new byte[81920];
            long lidos = 0;
            int n;
            while ((n = await corpo.ReadAsync(buffer, ct)) > 0)
            {
                lidos += n;
                if (lidos > LimitePedaco || up.Bytes + lidos > LimiteBytes)
                {
                    fs.SetLength(antes);
                    throw new Aviso("A gravação passou do tamanho máximo (4 GB).");
                }
                await fs.WriteAsync(buffer.AsMemory(0, n), ct);
            }
            up.Bytes += lidos;
            up.Proximo++;
            up.Ultimo = DateTime.Now;
        }
        finally
        {
            up.Trava.Release();
        }
    }

    /// <summary>
    /// Fecha o envio. Gravação de tela: <paramref name="nomeArquivo"/> vazio. Vídeo do computador: nome original do arquivo
    /// (a extensão diz o formato; o que o navegador não toca é convertido para MP4 em segundo plano).
    /// </summary>
    public async Task<int> FinalizarUploadAsync(string id, string usuario, int codEmp, string? titulo, string? mime, int? duracaoSeg,
        string? nomeArquivo = null)
    {
        var up = ObterUpload(id, usuario, codEmp);
        await up.Trava.WaitAsync();
        try
        {
            if (up.Bytes == 0) throw new Aviso("O arquivo ficou vazio.");
            string tipo, ext, origem = "GRAVACAO";
            if (!string.IsNullOrWhiteSpace(nomeArquivo))
            {
                ext = Path.GetExtension(nomeArquivo).TrimStart('.').ToLowerInvariant();
                if (!MimesArquivo.TryGetValue(ext, out tipo!)) throw new Aviso($"Formato .{ext} não é aceito. Use MP4, MOV, WEBM, MKV, AVI, WMV…");
                origem = "ARQUIVO";
                if (string.IsNullOrWhiteSpace(titulo))
                    titulo = Regex.Replace(Path.GetFileNameWithoutExtension(nomeArquivo).Replace('_', ' ').Replace('-', ' '), @"\s+", " ").Trim();
            }
            else
            {
                tipo = NormalizarMime(mime);
                ext = Extensao(tipo);
            }
            var rel = NovoRelativo(codEmp, ext);
            var destino = CaminhoFisico(rel)!;
            Directory.CreateDirectory(Path.GetDirectoryName(destino)!);
            File.Move(up.Temp, destino);
            _uploads.TryRemove(id, out _);
            var codigo = await InserirAsync(codEmp, titulo, rel, tipo, up.Bytes, duracaoSeg, origem, usuario, null, null, null, null);
            if (origem == "ARQUIVO" && await PrecisaConverterAsync(destino, ext))
            {
                _convertendo[codigo] = DateTime.Now;
                _ = Task.Run(() => ConverterAsync(codigo, codEmp, destino));
            }
            else await ProcessarAsync(codigo, destino);
            return codigo;
        }
        finally
        {
            up.Trava.Release();
        }
    }

    // ── Vídeos enviados do computador ──
    private static readonly Dictionary<string, string> MimesArquivo = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mp4"] = "video/mp4", ["m4v"] = "video/mp4", ["webm"] = "video/webm", ["mov"] = "video/quicktime", ["mkv"] = "video/x-matroska",
        ["avi"] = "video/x-msvideo", ["wmv"] = "video/x-ms-wmv", ["flv"] = "video/x-flv", ["3gp"] = "video/3gpp",
        ["mpg"] = "video/mpeg", ["mpeg"] = "video/mpeg", ["ts"] = "video/mp2t", ["mts"] = "video/mp2t"
    };

    private readonly ConcurrentDictionary<int, DateTime> _convertendo = new();

    /// <summary>Vídeo do computador sendo convertido para MP4 (a lista mostra "Convertendo…").</summary>
    public bool Convertendo(int codigo) => _convertendo.ContainsKey(codigo);

    /// <summary>O navegador não toca: formato fora de MP4/WEBM ou vídeo em HEVC (iPhone), por exemplo.</summary>
    private async Task<bool> PrecisaConverterAsync(string arquivo, string ext)
    {
        var exe = Ffmpeg();
        if (exe is null) return false;
        if (ext is not ("mp4" or "m4v" or "webm")) return true;
        var (_, info) = await RodarAsync(exe, ["-hide_banner", "-i", arquivo], TimeSpan.FromMinutes(1));
        var cod = Regex.Match(info, @"Video:\s*([a-z0-9_]+)", RegexOptions.IgnoreCase);
        var aud = Regex.Match(info, @"Audio:\s*([a-z0-9_]+)", RegexOptions.IgnoreCase);
        var videoOk = cod.Success && cod.Groups[1].Value.ToLowerInvariant() is "h264" or "vp8" or "vp9" or "av1";
        var audioOk = !aud.Success || aud.Groups[1].Value.ToLowerInvariant() is "aac" or "mp3" or "opus" or "vorbis";
        return !(videoOk && audioOk);
    }

    private async Task ConverterAsync(int codigo, int codEmp, string origem)
    {
        var exe = Ffmpeg();
        string? saida = null;
        try
        {
            if (exe is null) return;
            var rel = NovoRelativo(codEmp, "mp4");
            saida = CaminhoFisico(rel)!;
            Directory.CreateDirectory(Path.GetDirectoryName(saida)!);
            var (cod, log) = await RodarAsync(exe, ["-y", "-hide_banner", "-i", origem, "-map", "0:v:0", "-map", "0:a:0?",
                "-vf", "scale=trunc(iw/2)*2:trunc(ih/2)*2", "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-b:a", "128k", "-movflags", "+faststart", saida], TimeSpan.FromHours(3));
            if (cod != 0 || !File.Exists(saida) || new FileInfo(saida).Length == 0)
            {
                LogHelper.Log($"[VIDEOS] Não converteu o vídeo {codigo} para MP4 (código {cod}): {Ultimas(log, 600)}");
                return;
            }
            var thumb = Path.ChangeExtension(saida, ".jpg");
            var (_, info) = await RodarAsync(exe, ["-hide_banner", "-i", saida], TimeSpan.FromMinutes(1));
            var dur = LerDuracao(info);
            await RodarAsync(exe, ["-y", "-hide_banner", "-ss", dur is >= 2 ? "1" : "0", "-i", saida, "-frames:v", "1", "-vf", "scale=480:-2", "-q:v", "4", thumb],
                TimeSpan.FromMinutes(2));
            await using (var conn = await AbrirAsync())
            await using (var cmd = new SqlCommand(@"
UPDATE dbo.HelpVideo SET Arquivo=@a, Mime='video/mp4', TamanhoBytes=@b, DuracaoSeg=ISNULL(@d,DuracaoSeg), Miniatura=@m WHERE Codigo=@c", conn))
            {
                cmd.Parameters.Add("@a", SqlDbType.NVarChar, 300).Value = rel;
                cmd.Parameters.Add("@b", SqlDbType.BigInt).Value = new FileInfo(saida).Length;
                cmd.Parameters.Add("@d", SqlDbType.Int).Value = dur is > 0 ? (int)Math.Round(dur.Value) : DBNull.Value;
                cmd.Parameters.Add("@m", SqlDbType.NVarChar, 300).Value = File.Exists(thumb) ? Path.GetRelativePath(_pasta, thumb).Replace('\\', '/') : (object)DBNull.Value;
                cmd.Parameters.Add("@c", SqlDbType.Int).Value = codigo;
                await cmd.ExecuteNonQueryAsync();
            }
            saida = null;
            try { File.Delete(origem); } catch { }
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[VIDEOS] Erro ao converter o vídeo {codigo}: {ex.Message}");
        }
        finally
        {
            if (saida != null) try { File.Delete(saida); } catch { }
            _convertendo.TryRemove(codigo, out _);
        }
    }

    public void CancelarUpload(string id, string usuario, int codEmp)
    {
        if (!_uploads.TryGetValue(id ?? "", out var up) || up.Usuario != usuario || up.CodEmp != codEmp) return;
        _uploads.TryRemove(id!, out _);
        try { File.Delete(up.Temp); } catch { /* a limpeza apaga depois */ }
    }

    // ───────────────────────── A partir do ticket ─────────────────────────

    /// <summary>Guarda na biblioteca o vídeo que acabou de ser gravado no ticket (antes ou depois de enviar).</summary>
    public async Task<int> SalvarDoTicketAsync(byte[] dados, string? mime, string? titulo, string usuario, int codEmp,
        int? codTicket, int? codCliente, string? nomeCliente)
    {
        if (dados is not { Length: > 0 }) throw new Aviso("O vídeo está vazio.");
        var tipo = NormalizarMime(mime);
        var rel = NovoRelativo(codEmp, Extensao(tipo));
        var destino = CaminhoFisico(rel)!;
        Directory.CreateDirectory(Path.GetDirectoryName(destino)!);
        await File.WriteAllBytesAsync(destino, dados);
        var codigo = await InserirAsync(codEmp, titulo, rel, tipo, dados.LongLength, null, codTicket is > 0 ? "TICKET" : "GRAVACAO", usuario,
            codTicket is > 0 ? codTicket : null, null, codCliente, nomeCliente);
        await ProcessarAsync(codigo, destino);
        return codigo;
    }

    /// <summary>Guarda na biblioteca um vídeo que já está no histórico do ticket (TicketChamadoD).</summary>
    public async Task<int> SalvarDoHistoricoAsync(int codMensagem, int codTicket, string? titulo, string usuario, int codEmp,
        int? codCliente, string? nomeCliente)
    {
        byte[]? dados;
        string? mime, nome;
        await using (var conn = await AbrirAsync())
        {
            await using (var dup = new SqlCommand(
                "SELECT TOP 1 Codigo FROM dbo.HelpVideo WHERE CodTicketChamadoD=@d AND Excluido=0 AND Servidor=@srv", conn))
            {
                dup.Parameters.Add("@d", SqlDbType.Int).Value = codMensagem;
                dup.Parameters.Add("@srv", SqlDbType.VarChar, 60).Value = Servidor;
                if (await dup.ExecuteScalarAsync() is int ja) throw new Aviso($"Esse vídeo já está na biblioteca (vídeo nº {ja}).");
            }
            await using var cmd = new SqlCommand(@"
SELECT TOP 1 Video, VideoMimeType, VideoFileName, ArquivoVideo
FROM TicketChamadoD WHERE Codigo=@d AND CodTicketChamadoC=@t AND Video IS NOT NULL", conn);
            cmd.Parameters.Add("@d", SqlDbType.Int).Value = codMensagem;
            cmd.Parameters.Add("@t", SqlDbType.Int).Value = codTicket;
            await using var rd = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow);
            if (!await rd.ReadAsync()) throw new Aviso("Vídeo não encontrado no ticket.");
            mime = rd["VideoMimeType"] as string;
            nome = rd["VideoFileName"] as string;
            dados = await MidiaArquivo.ResolverAsync(rd["Video"], rd["ArquivoVideo"]);
        }
        if (dados is not { Length: > 0 }) throw new Aviso("O arquivo desse vídeo não foi encontrado.");
        if (string.IsNullOrWhiteSpace(mime) || !mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
            mime = Path.GetExtension(nome ?? "").Equals(".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4";

        var tipo = NormalizarMime(mime);
        var rel = NovoRelativo(codEmp, Extensao(tipo));
        var destino = CaminhoFisico(rel)!;
        Directory.CreateDirectory(Path.GetDirectoryName(destino)!);
        await File.WriteAllBytesAsync(destino, dados);
        var codigo = await InserirAsync(codEmp, titulo, rel, tipo, dados.LongLength, null, "TICKET", usuario,
            codTicket, codMensagem, codCliente, nomeCliente);
        await ProcessarAsync(codigo, destino);
        return codigo;
    }

    private async Task<int> InserirAsync(int codEmp, string? titulo, string rel, string mime, long bytes, int? duracao,
        string origem, string usuario, int? codTicket, int? codMensagem, int? codCliente, string? nomeCliente)
    {
        var t = LimparTitulo(titulo);
        if (t.Length == 0) t = $"Gravação de {DateTime.Now:dd/MM/yyyy HH:mm}";
        await using var conn = await AbrirAsync();
        await using var cmd = new SqlCommand(@"
INSERT INTO dbo.HelpVideo
    (CodEmp,Titulo,Arquivo,Mime,TamanhoBytes,DuracaoSeg,Origem,CodTicketChamadoC,CodTicketChamadoD,CodCliente,NomeCliente,Usuario,DataHora,Servidor)
VALUES (@e,@t,@a,@m,@b,@d,@o,@tk,@msg,@cli,@nc,@u,GETDATE(),@srv);
SELECT CAST(SCOPE_IDENTITY() AS int);", conn);
        cmd.Parameters.Add("@e", SqlDbType.Int).Value = codEmp;
        cmd.Parameters.Add("@t", SqlDbType.NVarChar, 200).Value = t;
        cmd.Parameters.Add("@a", SqlDbType.NVarChar, 300).Value = rel;
        cmd.Parameters.Add("@m", SqlDbType.VarChar, 60).Value = mime;
        cmd.Parameters.Add("@b", SqlDbType.BigInt).Value = bytes;
        cmd.Parameters.Add("@d", SqlDbType.Int).Value = duracao is > 0 and < 86400 ? duracao.Value : DBNull.Value;
        cmd.Parameters.Add("@o", SqlDbType.VarChar, 10).Value = origem;
        cmd.Parameters.Add("@tk", SqlDbType.Int).Value = codTicket is > 0 ? codTicket.Value : DBNull.Value;
        cmd.Parameters.Add("@msg", SqlDbType.Int).Value = codMensagem is > 0 ? codMensagem.Value : DBNull.Value;
        cmd.Parameters.Add("@cli", SqlDbType.Int).Value = codCliente is > 0 ? codCliente.Value : DBNull.Value;
        cmd.Parameters.Add("@nc", SqlDbType.NVarChar, 150).Value = string.IsNullOrWhiteSpace(nomeCliente) ? DBNull.Value : Corta(nomeCliente.Trim(), 150);
        cmd.Parameters.Add("@u", SqlDbType.VarChar, 50).Value = Corta(usuario.Trim(), 50);
        cmd.Parameters.Add("@srv", SqlDbType.VarChar, 60).Value = Servidor;
        var codigo = (int)(await cmd.ExecuteScalarAsync())!;
        LogHelper.Log($"[VIDEOS] {usuario} salvou o vídeo {codigo} ({origem}, {bytes / 1024 / 1024} MB): {t}");
        return codigo;
    }

    // ───────────────────────── FFmpeg (opcional) ─────────────────────────

    private string? Ffmpeg()
    {
        var candidatos = new List<string?> { _ffmpegConfig, @"C:\ffmpeg\bin\ffmpeg.exe", Path.Combine(AppContext.BaseDirectory, "ffmpeg", "ffmpeg.exe") };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidatos.Add(Path.Combine(dir.Trim('"'), OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"));
        return candidatos.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && File.Exists(c));
    }

    private static async Task<(int Codigo, string Saida)> RodarAsync(string exe, IEnumerable<string> args, TimeSpan limite)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var erro = p.StandardError.ReadToEndAsync();
        var saida = p.StandardOutput.ReadToEndAsync();
        using var cts = new CancellationTokenSource(limite);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, "tempo esgotado"); }
        await saida;
        return (p.ExitCode, await erro);
    }

    /// <summary>Corrige a duração/índice do arquivo (sem recodificar) e gera a miniatura.</summary>
    private async Task ProcessarAsync(int codigo, string arquivo)
    {
        var exe = Ffmpeg();
        if (exe is null) return;
        try
        {
            var ext = Path.GetExtension(arquivo);
            var temp = Path.ChangeExtension(arquivo, ".proc" + ext);
            var args = new List<string> { "-y", "-hide_banner", "-i", arquivo, "-map", "0", "-c", "copy", "-strict", "experimental" };
            if (ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase)) args.AddRange(["-movflags", "+faststart"]);
            args.Add(temp);
            var (cod, log) = await RodarAsync(exe, args, TimeSpan.FromMinutes(20));

            int? duracao = null;
            var tempos = Regex.Matches(log, @"time=(\d+):(\d{2}):(\d{2})\.(\d+)");
            if (tempos.Count > 0)
            {
                var m = tempos[^1];
                duracao = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + int.Parse(m.Groups[3].Value);
            }

            if (cod == 0 && File.Exists(temp) && new FileInfo(temp).Length > 0)
                File.Move(temp, arquivo, overwrite: true);
            else
            {
                try { File.Delete(temp); } catch { }
                LogHelper.Log($"[VIDEOS] FFmpeg não reorganizou o vídeo {codigo} (código {cod}); fica como foi gravado.");
            }

            var thumb = Path.ChangeExtension(arquivo, ".jpg");
            var inicio = duracao is >= 2 ? "1" : "0";
            await RodarAsync(exe, ["-y", "-hide_banner", "-ss", inicio, "-i", arquivo, "-frames:v", "1", "-vf", "scale=480:-2", "-q:v", "4", thumb],
                TimeSpan.FromMinutes(2));
            string? relThumb = File.Exists(thumb) ? Path.GetRelativePath(_pasta, thumb).Replace('\\', '/') : null;

            await using var conn = await AbrirAsync();
            await using var cmd = new SqlCommand(@"
UPDATE dbo.HelpVideo SET TamanhoBytes=@b, DuracaoSeg=ISNULL(@d,DuracaoSeg), Miniatura=ISNULL(@m,Miniatura) WHERE Codigo=@c", conn);
            cmd.Parameters.Add("@b", SqlDbType.BigInt).Value = new FileInfo(arquivo).Length;
            cmd.Parameters.Add("@d", SqlDbType.Int).Value = duracao is > 0 ? duracao.Value : DBNull.Value;
            cmd.Parameters.Add("@m", SqlDbType.NVarChar, 300).Value = (object?)relThumb ?? DBNull.Value;
            cmd.Parameters.Add("@c", SqlDbType.Int).Value = codigo;
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[VIDEOS] Falha ao processar o vídeo {codigo}: {ex.Message}");
        }
    }

    // ───────────────────────── Edição (FFmpeg) ─────────────────────────

    /// <summary>Editar precisa do FFmpeg no computador que roda o HELP.</summary>
    public bool PodeEditar => Ffmpeg() != null;

    public EdicaoEstado? EstadoEdicao(int codigo) => _edicoes.TryGetValue(codigo, out var e) ? e : null;

    public bool EmEdicao(int codigo) => _edicoes.TryGetValue(codigo, out var e) && !e.Concluida;

    // ── Análise para o editor (miniaturas + onda do áudio), guardada ao lado do arquivo ──
    private readonly ConcurrentDictionary<string, Analise> _analises = new(StringComparer.OrdinalIgnoreCase);

    public async Task<(Analise Analise, string? Sprite)> AnalisarAsync(int codigo, int codEmp)
    {
        var v = await ObterAsync(codigo);
        var fis = CaminhoFisico(v?.Caminho);
        if (v is null || v.CodEmp != codEmp || fis is null || !File.Exists(fis)) throw new Aviso("Vídeo não encontrado.");
        var sprite = fis + ".quadros.jpg";
        if (_analises.TryGetValue(fis, out var pronta)) return (pronta, File.Exists(sprite) ? sprite : null);

        var cache = fis + ".analise.json";
        if (File.Exists(cache))
        {
            try
            {
                var lida = System.Text.Json.JsonSerializer.Deserialize<Analise>(await File.ReadAllTextAsync(cache));
                if (lida is { Pronto: true }) { _analises[fis] = lida; return (lida, File.Exists(sprite) ? sprite : null); }
            }
            catch { /* refaz */ }
        }

        var nova = new Analise();
        if (!_analises.TryAdd(fis, nova)) return (_analises[fis], null);
        var exe = Ffmpeg();
        if (exe is null) { nova.Erro = "FFmpeg não instalado."; nova.Pronto = true; return (nova, null); }
        _ = Task.Run(() => ExecutarAnaliseAsync(exe, fis, sprite, cache, nova));
        return (nova, null);
    }

    private static async Task ExecutarAnaliseAsync(string exe, string fis, string sprite, string cache, Analise a)
    {
        try
        {
            var (_, info) = await RodarAsync(exe, ["-hide_banner", "-i", fis], TimeSpan.FromMinutes(1));
            a.Duracao = LerDuracao(info) ?? 0;
            var mv = Regex.Match(info, @"Video:.*?\b(\d{2,5})x(\d{2,5})\b");
            if (mv.Success) { a.Largura = int.Parse(mv.Groups[1].Value); a.Altura = int.Parse(mv.Groups[2].Value); }
            a.TemAudio = Regex.IsMatch(info, @"Stream #\d+:\d+.*Audio:");

            // Onda: áudio mono 2 kHz, pico por fatia (20 por segundo, no máximo 20 mil pontos)
            if (a.TemAudio)
            {
                var pps = a.Duracao > 1000 ? Math.Max(2, (int)(20000 / a.Duracao)) : 20;
                var porPonto = 2000 / pps;
                var picos = new List<byte>((int)(a.Duracao * pps) + 10);
                var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                foreach (var x in new[] { "-hide_banner", "-loglevel", "error", "-i", fis, "-vn", "-ac", "1", "-ar", "2000", "-f", "s16le", "pipe:1" }) psi.ArgumentList.Add(x);
                using (var p = Process.Start(psi)!)
                {
                    _ = p.StandardError.ReadToEndAsync();
                    var fluxo = p.StandardOutput.BaseStream;
                    var buf = new byte[8192];
                    int lidos, cont = 0, max = 0, sobra = -1;
                    while ((lidos = await fluxo.ReadAsync(buf)) > 0)
                    {
                        var i = 0;
                        if (sobra >= 0 && lidos > 0) { Amostra((short)(sobra | (buf[0] << 8))); i = 1; sobra = -1; }
                        for (; i + 1 < lidos; i += 2) Amostra((short)(buf[i] | (buf[i + 1] << 8)));
                        if (i < lidos) sobra = buf[i];
                    }
                    if (cont > 0) picos.Add((byte)Math.Min(255, max * 255 / 32768));
                    await p.WaitForExitAsync();

                    void Amostra(short v)
                    {
                        var abs = Math.Abs((int)v);
                        if (abs > max) max = abs;
                        if (++cont >= porPonto) { picos.Add((byte)Math.Min(255, max * 255 / 32768)); cont = 0; max = 0; }
                    }
                }
                // normaliza: o pico mais alto vira o topo (gravações costumam ser baixas)
                var topo = picos.Count > 0 ? picos.Max() : (byte)0;
                if (topo > 0) for (var i = 0; i < picos.Count; i++) picos[i] = (byte)Math.Min(255, picos[i] * 255 / topo);
                a.PontosPorSeg = pps;
                a.Onda = picos.ToArray();
            }

            // Miniaturas: até 200 quadros num mosaico de 10 colunas (160 px de largura cada)
            if (a.Duracao > 0)
            {
                var qtd = (int)Math.Clamp(Math.Ceiling(a.Duracao * 2), 20, 200);
                var intervalo = a.Duracao / qtd;
                var linhas = (int)Math.Ceiling(qtd / 10.0);
                var temp = sprite + ".tmp.jpg";
                var (cod, _) = await RodarAsync(exe, ["-y", "-hide_banner", "-loglevel", "error", "-threads", "2", "-i", fis,
                    "-vf", $"fps={(1 / intervalo).ToString("0.######", CultureInfo.InvariantCulture)},scale=160:-2,tile=10x{linhas}",
                    "-frames:v", "1", "-q:v", "6", temp], TimeSpan.FromMinutes(10));
                if (cod == 0 && File.Exists(temp))
                {
                    File.Move(temp, sprite, overwrite: true);
                    a.Quadros = qtd;
                    a.Colunas = 10;
                    a.Intervalo = intervalo;
                    a.QuadroL = 160;
                    a.QuadroA = a.Largura > 0 && a.Altura > 0 ? (int)(Math.Round(160.0 * a.Altura / a.Largura / 2) * 2) : 90;
                    a.TemQuadros = true;
                }
                else try { File.Delete(temp); } catch { }
            }
            a.Pronto = true;
            try { await File.WriteAllTextAsync(cache, System.Text.Json.JsonSerializer.Serialize(a)); } catch { }
        }
        catch (Exception ex)
        {
            a.Erro = ex.Message;
            a.Pronto = true;
        }
    }

    private static double? LerDuracao(string info)
    {
        var md = Regex.Match(info, @"Duration:\s*(\d+):(\d{2}):(\d{2}(?:\.\d+)?)");
        return md.Success
            ? int.Parse(md.Groups[1].Value) * 3600 + int.Parse(md.Groups[2].Value) * 60 + double.Parse(md.Groups[3].Value, CultureInfo.InvariantCulture)
            : null;
    }

    /// <summary>
    /// Começa a aplicar a edição em segundo plano (acompanhar por <see cref="EstadoEdicao"/>).
    /// Substituindo: o vídeo original vai para a pasta _originais e fica lá 30 dias. Como cópia: o original não muda.
    /// </summary>
    public async Task IniciarEdicaoAsync(int codigo, int codEmp, string usuario, bool admin, Edicao edicao)
    {
        var exe = Ffmpeg() ?? throw new Aviso(@"Para editar vídeos é preciso o FFmpeg no servidor (C:\ffmpeg\bin\ffmpeg.exe).");
        var v = await ObterAsync(codigo);
        if (v is null || v.CodEmp != codEmp) throw new Aviso("Vídeo não encontrado.");
        if (!edicao.Copia && !admin && !string.Equals(v.Usuario, usuario, StringComparison.OrdinalIgnoreCase))
            throw new Aviso("Só quem gravou o vídeo (ou um administrador) pode alterar. Use \"Salvar como cópia\".");
        var fis = CaminhoFisico(v.Caminho);
        if (fis is null || !File.Exists(fis)) throw new Aviso("O arquivo do vídeo não foi encontrado.");
        if (edicao.Clipes is not { Count: > 0 }) throw new Aviso("O vídeo ficaria vazio.");
        if (edicao.Clipes.Count > 400 || (edicao.Borroes?.Count ?? 0) > 30 || (edicao.Imagens?.Count ?? 0) > 40) throw new Aviso("Edição grande demais.");

        var estado = new EdicaoEstado { Codigo = codigo };
        if (_edicoes.TryGetValue(codigo, out var atual) && !atual.Concluida) throw new Aviso("Este vídeo já está sendo editado.");
        _edicoes[codigo] = estado;
        _ = Task.Run(() => ExecutarEdicaoAsync(exe, v, fis, edicao, usuario, estado));
    }

    private async Task ExecutarEdicaoAsync(string exe, VideoArquivo v, string fis, Edicao ed, string usuario, EdicaoEstado estado)
    {
        string? saida = null;
        var pngs = new List<string>();
        try
        {
            var (_, info) = await RodarAsync(exe, ["-hide_banner", "-i", fis], TimeSpan.FromMinutes(1));
            var duracao = LerDuracao(info) ?? v.DuracaoSeg ?? 0;
            if (duracao <= 0) duracao = ed.Clipes!.Max(c => c.Fim);
            var temAudio = Regex.IsMatch(info, @"Stream #\d+:\d+.*Audio:");

            var clipes = NormalizarClipes(ed.Clipes!, duracao);
            var total = clipes.Sum(c => (c.Fim - c.Ini) / c.Vel);
            if (total < 0.3) throw new Aviso("O vídeo ficaria vazio.");

            // Textos e destaques: PNG desenhado pelo navegador
            var imagens = new List<(string Arquivo, double Ini, double Fim)>();
            foreach (var im in ed.Imagens ?? [])
            {
                byte[] dados;
                try { dados = Convert.FromBase64String(im.Png.Contains(',') ? im.Png[(im.Png.IndexOf(',') + 1)..] : im.Png); }
                catch { throw new Aviso("Imagem de texto inválida."); }
                if (dados.Length < 8 || dados.Length > 6 * 1024 * 1024 || dados[0] != 0x89 || dados[1] != 0x50) throw new Aviso("Imagem de texto inválida.");
                var arq = Path.Combine(Path.GetTempPath(), $"helpvideo_{Guid.NewGuid():N}.png");
                await File.WriteAllBytesAsync(arq, dados);
                pngs.Add(arq);
                imagens.Add((arq, im.Ini, im.Fim));
            }

            var filtro = MontarFiltro(clipes, ed.Borroes ?? [], imagens.Select(i => (i.Ini, i.Fim)).ToList(), total, temAudio,
                Math.Clamp(ed.Volume, 0, 3), Math.Clamp(ed.FadeIn, 0, 10), Math.Clamp(ed.FadeOut, 0, 10), ed.Qualidade);
            var rel = NovoRelativo(v.CodEmp, "mp4");
            saida = CaminhoFisico(rel)!;
            Directory.CreateDirectory(Path.GetDirectoryName(saida)!);

            var args = new List<string> { "-y", "-hide_banner", "-nostats", "-progress", "pipe:1", "-i", fis };
            foreach (var im in imagens) args.AddRange(["-i", im.Arquivo]);
            args.AddRange(["-filter_complex", filtro, "-map", "[vout]"]);
            if (temAudio) args.AddRange(["-map", "[aout]", "-c:a", "aac", "-b:a", "128k"]);
            args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-pix_fmt", "yuv420p", "-movflags", "+faststart", saida]);

            var (cod, log) = await RodarComProgressoAsync(exe, args, TimeSpan.FromHours(3),
                seg => estado.Pct = Math.Clamp((int)(seg / total * 100), 0, 99));
            if (cod != 0 || !File.Exists(saida) || new FileInfo(saida).Length == 0)
            {
                LogHelper.Log($"[VIDEOS] FFmpeg falhou ao editar o vídeo {v.Codigo} (código {cod}): {Ultimas(log, 800)}");
                throw new Aviso("Não foi possível aplicar a edição neste vídeo.");
            }

            var thumb = Path.ChangeExtension(saida, ".jpg");
            await RodarAsync(exe, ["-y", "-hide_banner", "-ss", total >= 2 ? "1" : "0", "-i", saida, "-frames:v", "1", "-vf", "scale=480:-2", "-q:v", "4", thumb],
                TimeSpan.FromMinutes(2));
            object relThumb = File.Exists(thumb) ? Path.GetRelativePath(_pasta, thumb).Replace('\\', '/') : DBNull.Value;
            var tamanho = new FileInfo(saida).Length;

            if (ed.Copia)
            {
                await using var conn = await AbrirAsync();
                await using var cmd = new SqlCommand(@"
INSERT INTO dbo.HelpVideo
    (CodEmp,Titulo,Arquivo,Miniatura,Mime,TamanhoBytes,DuracaoSeg,Origem,CodTicketChamadoC,CodCliente,NomeCliente,Usuario,DataHora,Servidor)
SELECT CodEmp,@t,@a,@m,'video/mp4',@b,@d,Origem,CodTicketChamadoC,CodCliente,NomeCliente,@u,GETDATE(),Servidor
FROM dbo.HelpVideo WHERE Codigo=@c;
SELECT CAST(SCOPE_IDENTITY() AS int);", conn);
                var titulo = LimparTitulo(ed.Titulo);
                cmd.Parameters.Add("@t", SqlDbType.NVarChar, 200).Value = titulo.Length > 0 ? titulo : LimparTitulo(v.Titulo + " (editado)");
                cmd.Parameters.Add("@a", SqlDbType.NVarChar, 300).Value = rel;
                cmd.Parameters.Add("@m", SqlDbType.NVarChar, 300).Value = relThumb;
                cmd.Parameters.Add("@b", SqlDbType.BigInt).Value = tamanho;
                cmd.Parameters.Add("@d", SqlDbType.Int).Value = (int)Math.Round(total);
                cmd.Parameters.Add("@u", SqlDbType.VarChar, 50).Value = Corta(usuario.Trim(), 50);
                cmd.Parameters.Add("@c", SqlDbType.Int).Value = v.Codigo;
                estado.Codigo = (int)(await cmd.ExecuteScalarAsync())!;
                saida = null;
            }
            else
            {
                await using (var conn = await AbrirAsync())
                await using (var cmd = new SqlCommand(@"
UPDATE dbo.HelpVideo SET Arquivo=@a, Mime='video/mp4', TamanhoBytes=@b, DuracaoSeg=@d, Miniatura=@m
WHERE Codigo=@c AND Excluido=0", conn))
                {
                    cmd.Parameters.Add("@a", SqlDbType.NVarChar, 300).Value = rel;
                    cmd.Parameters.Add("@b", SqlDbType.BigInt).Value = tamanho;
                    cmd.Parameters.Add("@d", SqlDbType.Int).Value = (int)Math.Round(total);
                    cmd.Parameters.Add("@m", SqlDbType.NVarChar, 300).Value = relThumb;
                    cmd.Parameters.Add("@c", SqlDbType.Int).Value = v.Codigo;
                    if (await cmd.ExecuteNonQueryAsync() == 0) throw new Aviso("O vídeo foi excluído durante a edição.");
                }
                saida = null;
                // Original (miniatura e análise) vão para _originais; o navegador pode estar com o arquivo aberto, então tenta de novo depois
                _ = GuardarOriginalAsync(v.Codigo, [fis, CaminhoFisico(v.Miniatura), fis + ".quadros.jpg", fis + ".analise.json"]);
            }
            LogHelper.Log($"[VIDEOS] {usuario} editou o vídeo {v.Codigo}{(ed.Copia ? $" (cópia nº {estado.Codigo})" : "")}: {clipes.Count} clipe(s), " +
                $"{ed.Borroes?.Count ?? 0} borrão(ões), {imagens.Count} texto(s)/destaque(s); {Duracao((int?)Math.Round(duracao))} → {Duracao((int?)Math.Round(total))}");
            estado.Pct = 100;
        }
        catch (Aviso a)
        {
            estado.Erro = a.Message;
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[VIDEOS] Erro ao editar o vídeo {v.Codigo}: {ex.Message}");
            estado.Erro = "Não foi possível aplicar a edição.";
        }
        finally
        {
            if (saida != null) try { File.Delete(saida); File.Delete(Path.ChangeExtension(saida, ".jpg")); } catch { }
            foreach (var png in pngs) try { File.Delete(png); } catch { }
            estado.Concluida = true;
            _ = Task.Delay(TimeSpan.FromMinutes(10)).ContinueWith(_ => _edicoes.TryRemove(new KeyValuePair<int, EdicaoEstado>(v.Codigo, estado)));
        }
    }

    private async Task GuardarOriginalAsync(int codigo, string?[] arquivos)
    {
        var pasta = Path.Combine(_pasta, "_originais");
        Directory.CreateDirectory(pasta);
        foreach (var f in arquivos.Where(a => a != null && File.Exists(a)))
        {
            for (var t = 0; t < 10; t++)
            {
                try { File.Move(f!, Path.Combine(pasta, $"{codigo}_{DateTime.Now:yyyyMMddHHmmss}_{Path.GetFileName(f)}"), overwrite: true); break; }
                catch (IOException) { await Task.Delay(TimeSpan.FromSeconds(30)); }
                catch { break; }
            }
        }
    }

    /// <summary>Limita os clipes ao vídeo, velocidade entre 0,25 e 4 e descarta pedaços minúsculos.</summary>
    public static List<Clipe> NormalizarClipes(List<Clipe> clipes, double duracao) => clipes
        .Select(c => new Clipe(Math.Clamp(Math.Min(c.Ini, c.Fim), 0, duracao), Math.Clamp(Math.Max(c.Ini, c.Fim), 0, duracao),
            Math.Clamp(double.IsFinite(c.Vel) && c.Vel > 0 ? c.Vel : 1, 0.25, 4), c.Mudo))
        .Where(c => c.Fim - c.Ini >= 0.04)
        .ToList();

    private static string Atempo(double vel)
    {
        var partes = new List<string>();
        var v = vel;
        while (v > 2.0001) { partes.Add("atempo=2"); v /= 2; }
        while (v < 0.4999) { partes.Add("atempo=0.5"); v /= 0.5; }
        if (Math.Abs(v - 1) > 0.0001) partes.Add("atempo=" + v.ToString("0.####", CultureInfo.InvariantCulture));
        return string.Join(",", partes);
    }

    /// <summary>
    /// Filtro do FFmpeg: monta a sequência (clipes na ordem, com velocidade e mudo), depois borrões, textos/destaques
    /// (entradas 1..n), transições de entrada/saída, qualidade e volume. Tempos dos efeitos = tempo do vídeo editado.
    /// </summary>
    public static string MontarFiltro(List<Clipe> clipes, List<Borrao> borroes, List<(double Ini, double Fim)> imagens, double total,
        bool temAudio, double volume = 1, double fadeIn = 0, double fadeOut = 0, string? qualidade = null)
    {
        static string N(double d) => Math.Round(d, 3).ToString("0.###", CultureInfo.InvariantCulture);
        var g = new System.Text.StringBuilder();
        var k = clipes.Count;

        g.Append("[0:v]scale=trunc(iw/2)*2:trunc(ih/2)*2,setsar=1");
        g.Append(k == 1 ? "[s0];" : $",split={k}{string.Concat(Enumerable.Range(0, k).Select(j => $"[s{j}]"))};");
        if (temAudio) g.Append(k == 1 ? "[0:a]anull[r0];" : $"[0:a]asplit={k}{string.Concat(Enumerable.Range(0, k).Select(j => $"[r{j}]"))};");
        for (var j = 0; j < k; j++)
        {
            var c = clipes[j];
            var pts = Math.Abs(c.Vel - 1) < 0.0001 ? "PTS-STARTPTS" : $"(PTS-STARTPTS)/{N(c.Vel)}";
            g.Append($"[s{j}]trim=start={N(c.Ini)}:end={N(c.Fim)},setpts={pts}[t{j}];");
            if (temAudio)
            {
                var extra = Atempo(c.Vel);
                g.Append($"[r{j}]atrim=start={N(c.Ini)}:end={N(c.Fim)},asetpts=PTS-STARTPTS{(extra.Length > 0 ? "," + extra : "")}{(c.Mudo ? ",volume=0" : "")}[u{j}];");
            }
        }
        if (k == 1)
            g.Append(temAudio ? "[t0]null[vc];[u0]anull[ac];" : "[t0]null[vc];");
        else
        {
            g.Append(string.Concat(Enumerable.Range(0, k).Select(j => temAudio ? $"[t{j}][u{j}]" : $"[t{j}]")));
            g.Append(temAudio ? $"concat=n={k}:v=1:a=1[vc][ac];" : $"concat=n={k}:v=1:a=0[vc];");
        }

        var v = "[vc]";
        var i = 0;
        foreach (var b in borroes)
        {
            var x = Math.Clamp(b.X, 0, 0.98);
            var y = Math.Clamp(b.Y, 0, 0.98);
            var w = Math.Clamp(b.W, 0.02, 1 - x);
            var h = Math.Clamp(b.H, 0.02, 1 - y);
            var bi = Math.Clamp(Math.Min(b.Ini, b.Fim), 0, total);
            var bf = Math.Clamp(Math.Max(b.Ini, b.Fim), 0, total);
            if (bf - bi < 0.04) continue;
            g.Append($"{v}split=2[m{i}][c{i}];");
            g.Append($"[c{i}]crop=w=trunc(iw*{N(w)}/2)*2:h=trunc(ih*{N(h)}/2)*2:x=trunc(iw*{N(x)}):y=trunc(ih*{N(y)}),gblur=sigma=30:steps=3[b{i}];");
            g.Append($"[m{i}][b{i}]overlay=x=trunc(main_w*{N(x)}):y=trunc(main_h*{N(y)}):enable='between(t,{N(bi)},{N(bf)})'[vb{i}];");
            v = $"[vb{i}]";
            i++;
        }
        for (var j = 0; j < imagens.Count; j++)
        {
            var ii = Math.Clamp(Math.Min(imagens[j].Ini, imagens[j].Fim), 0, total);
            var ff = Math.Clamp(Math.Max(imagens[j].Ini, imagens[j].Fim), 0, total);
            g.Append($"[{j + 1}:v]format=rgba[im{j}];{v}[im{j}]overlay=0:0:format=auto:enable='between(t,{N(ii)},{N(ff)})'[vi{j}];");
            v = $"[vi{j}]";
        }

        var fim = new List<string>();
        if (fadeIn > 0) fim.Add($"fade=t=in:st=0:d={N(Math.Min(fadeIn, total / 2))}");
        if (fadeOut > 0) fim.Add($"fade=t=out:st={N(Math.Max(0, total - Math.Min(fadeOut, total / 2)))}:d={N(Math.Min(fadeOut, total / 2))}");
        if (qualidade == "720") fim.Add("scale=-2:'min(720,ih)'");
        else if (qualidade == "1080") fim.Add("scale=-2:'min(1080,ih)'");
        fim.Add("format=yuv420p");
        g.Append($"{v}{string.Join(",", fim)}[vout]");

        if (temAudio)
        {
            var a = new List<string>();
            if (Math.Abs(volume - 1) > 0.001) a.Add($"volume={N(volume)}");
            if (fadeIn > 0) a.Add($"afade=t=in:st=0:d={N(Math.Min(fadeIn, total / 2))}");
            if (fadeOut > 0) a.Add($"afade=t=out:st={N(Math.Max(0, total - Math.Min(fadeOut, total / 2)))}:d={N(Math.Min(fadeOut, total / 2))}");
            g.Append(a.Count > 0 ? $";[ac]{string.Join(",", a)}[aout]" : ";[ac]anull[aout]");
        }
        return g.ToString();
    }

    /// <summary>Roda o FFmpeg lendo o "-progress pipe:1" (segundos já gerados) enquanto trabalha.</summary>
    private static async Task<(int Codigo, string Log)> RodarComProgressoAsync(string exe, IEnumerable<string> args, TimeSpan limite, Action<double> progresso)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var erro = p.StandardError.ReadToEndAsync();
        var leitura = Task.Run(async () =>
        {
            string? linha;
            while ((linha = await p.StandardOutput.ReadLineAsync()) != null)
            {
                if (linha.StartsWith("out_time_us=") && long.TryParse(linha[12..], out var us) && us > 0) progresso(us / 1_000_000d);
                else if (linha.StartsWith("out_time_ms=") && long.TryParse(linha[12..], out var ms) && ms > 0) progresso(ms / 1_000_000d);
            }
        });
        using var cts = new CancellationTokenSource(limite);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, "tempo esgotado"); }
        await leitura;
        return (p.ExitCode, await erro);
    }

    private static string Ultimas(string texto, int max) => texto.Length <= max ? texto : texto[^max..];

    /// <summary>Bytes do arquivo atual (para o ticket anexar o vídeo editado).</summary>
    public async Task<(byte[] Dados, string Mime, string Nome)?> LerArquivoAsync(int codigo, int codEmp)
    {
        var v = await ObterAsync(codigo);
        var fis = CaminhoFisico(v?.Caminho);
        if (v is null || v.CodEmp != codEmp || fis is null || !File.Exists(fis)) return null;
        var invalidos = Path.GetInvalidFileNameChars();
        var nome = new string(v.Titulo.Select(c => invalidos.Contains(c) ? '_' : c).ToArray()).Trim();
        if (nome.Length == 0) nome = "video";
        if (nome.Length > 60) nome = nome[..60];
        return (await File.ReadAllBytesAsync(fis), v.Mime, nome + Path.GetExtension(fis));
    }

    // ───────────────────────── Vídeo grande: link para assistir ─────────────────────────
    // O BaileysHelp recebe a mídia em base64 (limite de 64 MB por envio) e o WhatsApp aceita vídeo até 64–100 MB.
    // Acima de "Videos:LimiteWhatsAppMB" (padrão 40 MB) o cliente recebe uma mensagem com um link assinado
    // (/assistir/{codigo}), que abre o vídeo no navegador do celular. O link não expira (o cliente pode rever quando quiser);
    // para limitar, "Videos:DiasLinkAssistir" = quantidade de dias. Vídeo excluído da biblioteca deixa de abrir.

    public long LimiteWhatsAppBytes => _limiteWhatsAppBytes;

    public bool GrandeDemaisParaWhatsApp(long bytes) => bytes > _limiteWhatsAppBytes;

    public string LinkAssistir(int codigo, out DateTime? validoAte)
    {
        validoAte = _diasLinkAssistir > 0 ? DateTime.Now.Date.AddDays(_diasLinkAssistir + 1).AddSeconds(-1) : null;
        var x = validoAte is { } v ? new DateTimeOffset(v).ToUnixTimeSeconds() : 0;   // x=0: sem validade
        return $"{_urlPublica}/assistir/{codigo}?x={x}&s={AssinaturaHelp.Assinar("video-assistir", $"{codigo}|{x}")}";
    }

    /// <summary>Texto que vai para o cliente no lugar do vídeo. Também deixa o vídeo em MP4 (o iPhone não toca WEBM).</summary>
    public async Task<string> MensagemLinkAsync(int codigo, string? tituloParaCliente = null)
    {
        var v = await ObterAsync(codigo) ?? throw new Aviso("Vídeo não encontrado na biblioteca.");
        GarantirMp4(v);
        var link = LinkAssistir(codigo, out var validoAte);
        var titulo = string.IsNullOrWhiteSpace(tituloParaCliente) ? v.Titulo : tituloParaCliente.Trim();
        var dur = Duracao(v.DuracaoSeg);
        return $"🎬 *{titulo}*{(dur.Length > 0 ? $" ({dur})" : "")}\n" +
               $"Toque no link para assistir:\n{link}" +
               (validoAte is { } ate ? $"\n\n_Link válido até {ate:dd/MM/yyyy}._" : "");
    }

    private void GarantirMp4(VideoArquivo v)
    {
        if (v.Mime == "video/mp4" || Ffmpeg() is null || _convertendo.ContainsKey(v.Codigo)) return;
        var fis = CaminhoFisico(v.Caminho);
        if (fis is null || !File.Exists(fis)) return;
        _convertendo[v.Codigo] = DateTime.Now;
        _ = Task.Run(() => ConverterAsync(v.Codigo, v.CodEmp, fis));
    }

    // ───────────────────────── Auxiliares ─────────────────────────

    /// <summary>Caminho físico de um relativo gravado no banco (null se sair da pasta de vídeos).</summary>
    public string? CaminhoFisico(string? relativo)
    {
        if (string.IsNullOrWhiteSpace(relativo)) return null;
        var rel = relativo.Replace('\\', '/').Trim('/');
        if (rel.Contains("..") || rel.Contains(':')) return null;
        var completo = Path.GetFullPath(Path.Combine(_pasta, rel.Replace('/', Path.DirectorySeparatorChar)));
        return completo.StartsWith(_pasta + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? completo : null;
    }

    private static string NovoRelativo(int codEmp, string ext) =>
        $"{DateTime.Now:yyyy}/{DateTime.Now:MM}/{codEmp}_{DateTime.Now:ddHHmmss}_{Guid.NewGuid().ToString("N")[..10]}.{ext}";

    private static string NormalizarMime(string? mime)
    {
        var m = (mime ?? "").Split(';')[0].Trim().ToLowerInvariant();
        return m is "video/mp4" or "video/webm" or "video/quicktime" or "video/x-matroska" ? m : "video/mp4";
    }

    private static string Extensao(string mime) => mime switch
    {
        "video/webm" => "webm",
        "video/quicktime" => "mov",
        "video/x-matroska" => "mkv",
        _ => "mp4"
    };

    private static string LimparTitulo(string? t)
    {
        var s = Regex.Replace((t ?? "").Trim(), @"\s+", " ");
        return s.Length > 200 ? s[..200] : s;
    }

    private static string Corta(string s, int max) => s.Length > max ? s[..max] : s;

    /// <summary>Apaga gravações interrompidas (mais de 1 dia) e excluídos com mais de 30 dias.</summary>
    private void Limpar()
    {
        try
        {
            var temp = Path.Combine(_pasta, "_temp");
            if (Directory.Exists(temp))
                foreach (var f in Directory.GetFiles(temp))
                    if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-1)) try { File.Delete(f); } catch { }
            foreach (var sub in new[] { "_excluidos", "_originais" })
            {
                var lixeira = Path.Combine(_pasta, sub);
                if (Directory.Exists(lixeira))
                    foreach (var f in Directory.GetFiles(lixeira))
                        if (File.GetLastWriteTime(f) < DateTime.Now.AddDays(-30)) try { File.Delete(f); } catch { }
            }
            foreach (var (id, up) in _uploads)
                if (up.Ultimo < DateTime.Now.AddHours(-6)) _uploads.TryRemove(id, out _);
        }
        catch { /* limpeza nunca derruba nada */ }
    }

    public static string Tamanho(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => (bytes / 1024d / 1024 / 1024).ToString("0.0", CultureInfo.GetCultureInfo("pt-BR")) + " GB",
        >= 1024L * 1024 => (bytes / 1024d / 1024).ToString("0.0", CultureInfo.GetCultureInfo("pt-BR")) + " MB",
        _ => Math.Max(1, bytes / 1024) + " KB"
    };

    public static string Duracao(int? seg) => seg is not > 0 ? "" :
        seg >= 3600 ? $"{seg / 3600}:{seg % 3600 / 60:00}:{seg % 60:00}" : $"{seg / 60}:{seg % 60:00}";
}
