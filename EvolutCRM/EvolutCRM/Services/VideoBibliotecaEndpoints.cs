using System.Text.Json;

namespace EvolutCRM.Services;

/// <summary>
/// Rotas da biblioteca de vídeos.
///   • Gravação (navegador → HELP, em pedaços enquanto grava): /api/videos/gravacao/...
///     O navegador não tem login de API: o Blazor entrega uma credencial assinada (usuário, empresa e validade)
///     no MainLayout, e o JS manda nos cabeçalhos X-Video-U / X-Video-E / X-Video-X / X-Video-S.
///   • Assistir / baixar / miniatura: /api/videos/{codigo}/... com link assinado gerado pelo próprio HELP.
/// </summary>
public static class VideoBibliotecaEndpoints
{
    private const int HorasCredencial = 16;

    public sealed record Credencial(string u, int e, long x, string s);
    public sealed record FinalizarPedido(string? Titulo, string? Mime, int? DuracaoSeg, string? Nome = null);

    /// <summary>Credencial para o navegador gravar vídeos em nome do usuário logado (vale 16 horas).</summary>
    public static Credencial CredencialGravacao(string usuario, int codEmp)
    {
        var u = (usuario ?? "").Trim().ToUpperInvariant();
        var x = DateTimeOffset.UtcNow.AddHours(HorasCredencial).ToUnixTimeSeconds();
        return new Credencial(u, codEmp, x, AssinaturaHelp.Assinar("video-gravar", $"{u}|{codEmp}|{x}"));
    }

    public static string LinkArquivo(int codigo) => $"/api/videos/{codigo}/arquivo?s={AssinaturaHelp.Assinar("video-lib", codigo.ToString())}";
    public static string LinkDownload(int codigo) => LinkArquivo(codigo) + "&baixar=1";
    public static string LinkQuadros(int codigo) => $"/api/videos/{codigo}/quadros?s={AssinaturaHelp.Assinar("video-lib", codigo.ToString())}";
    public static string LinkMiniatura(int codigo) => $"/api/videos/{codigo}/miniatura?s={AssinaturaHelp.Assinar("video-lib", codigo.ToString())}";

    private static (string Usuario, int CodEmp)? Autor(HttpContext http)
    {
        var h = http.Request.Headers;
        var u = Uri.UnescapeDataString(h["X-Video-U"].ToString()).Trim().ToUpperInvariant();
        if (!int.TryParse(h["X-Video-E"], out var e) || !long.TryParse(h["X-Video-X"], out var x)) return null;
        if (u.Length == 0 || x < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        if (!AssinaturaHelp.Confere("video-gravar", $"{u}|{e}|{x}", h["X-Video-S"])) return null;
        return (u, e);
    }

    private static IResult Erro(Exception ex) => ex switch
    {
        VideoBibliotecaService.Aviso a => Results.Json(new { erro = a.Message }, statusCode: 400),
        OperationCanceledException => Results.StatusCode(499),
        _ => Results.Json(new { erro = "Falha ao gravar o vídeo no servidor." }, statusCode: 500)
    };

    public static void MapVideoBibliotecaEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/api/videos");

        g.MapPost("/gravacao/iniciar", (HttpContext http, VideoBibliotecaService videos) =>
        {
            if (Autor(http) is not { } a) return Results.Unauthorized();
            try { return Results.Json(new { id = videos.IniciarUpload(a.Usuario, a.CodEmp) }); }
            catch (Exception ex) { LogHelper.Log($"[VIDEOS] Falha ao iniciar gravação: {ex.Message}"); return Erro(ex); }
        });

        g.MapPost("/gravacao/{id}/pedaco", async (HttpContext http, string id, int n, VideoBibliotecaService videos) =>
        {
            if (Autor(http) is not { } a) return Results.Unauthorized();
            try
            {
                await videos.GravarPedacoAsync(id, a.Usuario, a.CodEmp, n, http.Request.Body, http.Request.ContentLength, http.RequestAborted);
                return Results.Ok();
            }
            catch (Exception ex) { return Erro(ex); }
        });

        g.MapPost("/gravacao/{id}/finalizar", async (HttpContext http, string id, VideoBibliotecaService videos) =>
        {
            if (Autor(http) is not { } a) return Results.Unauthorized();
            try
            {
                var p = await JsonSerializer.DeserializeAsync<FinalizarPedido>(http.Request.Body,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, http.RequestAborted);
                var codigo = await videos.FinalizarUploadAsync(id, a.Usuario, a.CodEmp, p?.Titulo, p?.Mime, p?.DuracaoSeg, p?.Nome);
                return Results.Json(new { codigo, link = LinkArquivo(codigo), podeEditar = videos.PodeEditar });
            }
            catch (Exception ex)
            {
                if (ex is not VideoBibliotecaService.Aviso) LogHelper.Log($"[VIDEOS] Falha ao finalizar gravação de {a.Usuario}: {ex.Message}");
                return Erro(ex);
            }
        });

        g.MapPost("/gravacao/{id}/cancelar", (HttpContext http, string id, VideoBibliotecaService videos) =>
        {
            if (Autor(http) is not { } a) return Results.Unauthorized();
            videos.CancelarUpload(id, a.Usuario, a.CodEmp);
            return Results.Ok();
        });

        g.MapGet("/{codigo:int}/arquivo", async (HttpContext http, int codigo, string? s, int? baixar, VideoBibliotecaService videos) =>
        {
            if (!AssinaturaHelp.Confere("video-lib", codigo.ToString(), s)) return Results.NotFound();
            var v = await videos.ObterAsync(codigo);
            var fis = videos.CaminhoFisico(v?.Caminho);
            if (v is null || fis is null || !File.Exists(fis)) return Results.NotFound("Vídeo não encontrado.");
            // no-cache + Last-Modified: depois de editado o vídeo muda de arquivo e o navegador não pode usar o antigo
            http.Response.Headers.CacheControl = "private, no-cache";
            var nome = NomeArquivo(v.Titulo) + Path.GetExtension(fis);
            var alterado = new DateTimeOffset(File.GetLastWriteTimeUtc(fis));
            return baixar == 1
                ? Results.File(fis, v.Mime, fileDownloadName: nome, lastModified: alterado, enableRangeProcessing: true)
                : Results.File(fis, v.Mime, lastModified: alterado, enableRangeProcessing: true);
        });

        g.MapGet("/{codigo:int}/miniatura", async (HttpContext http, int codigo, string? s, VideoBibliotecaService videos) =>
        {
            if (!AssinaturaHelp.Confere("video-lib", codigo.ToString(), s)) return Results.NotFound();
            var v = await videos.ObterAsync(codigo);
            var fis = videos.CaminhoFisico(v?.Miniatura);
            if (fis is null || !File.Exists(fis)) return Results.NotFound();
            http.Response.Headers.CacheControl = "private, no-cache";
            return Results.File(fis, "image/jpeg", lastModified: new DateTimeOffset(File.GetLastWriteTimeUtc(fis)));
        });

        // Edição: cortes e áreas borradas, aplicados pelo FFmpeg em segundo plano
        g.MapPost("/{codigo:int}/editar", async (HttpContext http, int codigo, VideoBibliotecaService videos, AdminService admin) =>
        {
            if (Autor(http) is not { } a) return Results.Unauthorized();
            try
            {
                var ed = await JsonSerializer.DeserializeAsync<VideoBibliotecaService.Edicao>(http.Request.Body,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, http.RequestAborted)
                    ?? throw new VideoBibliotecaService.Aviso("Edição vazia.");
                var ehAdmin = await admin.UsuarioTemPermissaoAsync(a.Usuario, "ADMIN_ACESSAR");
                await videos.IniciarEdicaoAsync(codigo, a.CodEmp, a.Usuario, ehAdmin, ed);
                return Results.Accepted();
            }
            catch (Exception ex)
            {
                if (ex is not VideoBibliotecaService.Aviso) LogHelper.Log($"[VIDEOS] Falha ao iniciar edição do vídeo {codigo}: {ex.Message}");
                return Erro(ex);
            }
        });

        g.MapGet("/{codigo:int}/edicao", (HttpContext http, int codigo, VideoBibliotecaService videos) =>
        {
            if (Autor(http) is null) return Results.Unauthorized();
            var e = videos.EstadoEdicao(codigo);
            http.Response.Headers.CacheControl = "no-store";
            if (e is null) return Results.Json(new { concluida = true, pct = 100, erro = (string?)null, codigo });
            return Results.Json(new { concluida = e.Concluida, pct = e.Pct, erro = e.Erro, codigo = e.Codigo });
        });

        // Editor: miniaturas (mosaico) e forma de onda para desenhar a linha do tempo
        g.MapGet("/{codigo:int}/analise", async (HttpContext http, int codigo, VideoBibliotecaService videos) =>
        {
            if (Autor(http) is not { } a) return Results.Unauthorized();
            try
            {
                var (an, sprite) = await videos.AnalisarAsync(codigo, a.CodEmp);
                http.Response.Headers.CacheControl = "no-store";
                return Results.Json(new
                {
                    pronto = an.Pronto, erro = an.Erro, duracao = an.Duracao, largura = an.Largura, altura = an.Altura,
                    temAudio = an.TemAudio, pontosPorSeg = an.PontosPorSeg,
                    onda = an.Pronto && an.Onda != null ? Convert.ToBase64String(an.Onda) : null,
                    quadros = an.Pronto && an.TemQuadros && sprite != null
                        ? new { link = LinkQuadros(codigo), qtd = an.Quadros, colunas = an.Colunas, intervalo = an.Intervalo, l = an.QuadroL, a = an.QuadroA }
                        : null
                });
            }
            catch (Exception ex) { return Erro(ex); }
        });

        g.MapGet("/{codigo:int}/quadros", async (HttpContext http, int codigo, string? s, VideoBibliotecaService videos) =>
        {
            if (!AssinaturaHelp.Confere("video-lib", codigo.ToString(), s)) return Results.NotFound();
            var v = await videos.ObterAsync(codigo);
            var fis = videos.CaminhoFisico(v?.Caminho);
            if (fis is null || !File.Exists(fis + ".quadros.jpg")) return Results.NotFound();
            http.Response.Headers.CacheControl = "private, no-cache";
            return Results.File(fis + ".quadros.jpg", "image/jpeg", lastModified: new DateTimeOffset(File.GetLastWriteTimeUtc(fis + ".quadros.jpg")));
        });
    }

    private static string NomeArquivo(string titulo)
    {
        var invalidos = Path.GetInvalidFileNameChars();
        var nome = new string(titulo.Select(c => invalidos.Contains(c) ? '_' : c).ToArray()).Trim();
        return nome.Length == 0 ? "video" : nome.Length > 80 ? nome[..80] : nome;
    }
}
