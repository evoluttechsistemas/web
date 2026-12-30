using System.Net;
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
        MapAssistir(app);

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

    // ───────────── Página pública: o cliente assiste pelo link enviado no WhatsApp (vídeo grande) ─────────────
    private sealed record LinkCliente(VideoBibliotecaService.VideoArquivo Video, string Arquivo, string Query);

    private static async Task<(LinkCliente? Ok, IResult? Falha)> ConferirLinkAsync(int codigo, long? x, string? s,
        VideoBibliotecaService videos, bool pagina)
    {
        IResult Falha(int status, string titulo, string texto) => pagina
            ? Results.Content(PaginaAviso(titulo, texto), "text/html; charset=utf-8", statusCode: status)
            : Results.StatusCode(status);

        if (x is not long exp || !AssinaturaHelp.Confere("video-assistir", $"{codigo}|{exp}", s))
            return (null, Falha(404, "Link inválido", "Confira se o link foi copiado inteiro ou peça um novo ao atendimento."));
        if (exp > 0 && exp < DateTimeOffset.UtcNow.ToUnixTimeSeconds())   // x=0: link sem validade
            return (null, Falha(410, "Este link expirou", "Peça ao atendimento para enviar o vídeo de novo."));
        var v = await videos.ObterAsync(codigo);
        var fis = videos.CaminhoFisico(v?.Caminho);
        if (v is null || fis is null || !File.Exists(fis))
            return (null, Falha(404, "Vídeo indisponível", "Este vídeo não está mais disponível. Fale com o atendimento."));
        return (new LinkCliente(v, fis, $"?x={exp}&s={Uri.EscapeDataString(s!)}"), null);
    }

    private static void MapAssistir(WebApplication app)
    {
        app.MapGet("/assistir/{codigo:int}", async (HttpContext http, int codigo, long? x, string? s, VideoBibliotecaService videos) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
            var (ok, falha) = await ConferirLinkAsync(codigo, x, s, videos, pagina: true);
            if (ok is null) return falha!;
            var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
            var capa = videos.CaminhoFisico(ok.Video.Miniatura) is { } m && File.Exists(m) ? $"/assistir/{codigo}/capa{ok.Query}" : null;
            return Results.Content(PaginaAssistir(ok.Video.Titulo, VideoBibliotecaService.Duracao(ok.Video.DuracaoSeg),
                $"/assistir/{codigo}/arquivo{ok.Query}", capa, capa is null ? null : baseUrl + capa, ok.Video.Mime),
                "text/html; charset=utf-8");
        });

        app.MapGet("/assistir/{codigo:int}/arquivo", async (HttpContext http, int codigo, long? x, string? s, int? baixar, VideoBibliotecaService videos) =>
        {
            var (ok, falha) = await ConferirLinkAsync(codigo, x, s, videos, pagina: false);
            if (ok is null) return falha!;
            http.Response.Headers.CacheControl = "private, no-cache";
            var alterado = new DateTimeOffset(File.GetLastWriteTimeUtc(ok.Arquivo));
            return baixar == 1
                ? Results.File(ok.Arquivo, ok.Video.Mime, fileDownloadName: NomeArquivo(ok.Video.Titulo) + Path.GetExtension(ok.Arquivo),
                    lastModified: alterado, enableRangeProcessing: true)
                : Results.File(ok.Arquivo, ok.Video.Mime, lastModified: alterado, enableRangeProcessing: true);
        });

        app.MapGet("/assistir/{codigo:int}/capa", async (HttpContext http, int codigo, long? x, string? s, VideoBibliotecaService videos) =>
        {
            var (ok, falha) = await ConferirLinkAsync(codigo, x, s, videos, pagina: false);
            if (ok is null) return falha!;
            var fis = videos.CaminhoFisico(ok.Video.Miniatura);
            if (fis is null || !File.Exists(fis)) return Results.NotFound();
            http.Response.Headers.CacheControl = "private, max-age=3600";
            return Results.File(fis, "image/jpeg");
        });
    }

    private const string EstiloPagina = """
        *{box-sizing:border-box}
        body{margin:0;font-family:'Segoe UI',Roboto,Arial,sans-serif;background:#F0FEFD;color:#0f2b3a;min-height:100vh;display:flex;flex-direction:column}
        header{background:linear-gradient(135deg,#0196AA,#156494);color:#fff;padding:14px 18px;font-weight:700;letter-spacing:.02em}
        main{flex:1;width:100%;max-width:960px;margin:0 auto;padding:18px 14px 28px}
        h1{font-size:20px;margin:4px 0 4px;color:#156494;line-height:1.3}
        .dur{color:#4b6b7a;font-size:14px;margin-bottom:14px}
        .video{background:#000;border-radius:14px;overflow:hidden;box-shadow:0 6px 24px rgba(21,100,148,.18)}
        video{display:block;width:100%;max-height:78vh;background:#000}
        .acoes{margin-top:16px;display:flex;gap:10px;flex-wrap:wrap}
        a.btn{display:inline-flex;align-items:center;gap:8px;padding:10px 16px;border-radius:10px;text-decoration:none;font-weight:600;
              background:#fff;color:#156494;border:1.5px solid #0196AA}
        .aviso{background:#fff;border:1.5px solid #0196AA;border-radius:14px;padding:22px;margin-top:20px;text-align:center}
        .aviso h1{margin-bottom:10px}
        footer{text-align:center;color:#4b6b7a;font-size:12px;padding:16px}
        """;

    private static string PaginaAssistir(string titulo, string duracao, string arquivo, string? capa, string? capaAbsoluta, string mime)
    {
        var t = WebUtility.HtmlEncode(titulo);
        var og = capaAbsoluta is null ? "" : $"""<meta property="og:image" content="{WebUtility.HtmlEncode(capaAbsoluta)}">""";
        var poster = capa is null ? "" : $""" poster="{WebUtility.HtmlEncode(capa)}" """;
        var durHtml = "<div class=\"dur\">" + (duracao.Length > 0 ? "Duração: " + WebUtility.HtmlEncode(duracao) : "") + "</div>";
        var descricao = "Vídeo enviado pelo atendimento EvolutTech" + (duracao.Length > 0 ? " · " + duracao : "");
        return $"""
            <!DOCTYPE html>
            <html lang="pt-BR"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex, nofollow">
            <title>{t}</title>
            <meta property="og:title" content="{t}">
            <meta property="og:description" content="{WebUtility.HtmlEncode(descricao)}">
            {og}
            <style>{EstiloPagina}</style></head>
            <body><header>EvolutTech · Atendimento</header>
            <main>
              <h1>🎬 {t}</h1>
              {durHtml}
              <div class="video"><video controls playsinline preload="metadata"{poster}><source src="{WebUtility.HtmlEncode(arquivo)}" type="{WebUtility.HtmlEncode(mime)}"></video></div>
              <div class="acoes"><a class="btn" href="{WebUtility.HtmlEncode(arquivo)}&baixar=1">⬇ Baixar vídeo</a></div>
            </main>
            <footer>EvolutTech Sistemas</footer></body></html>
            """;
    }

    private static string PaginaAviso(string titulo, string texto) => $"""
        <!DOCTYPE html>
        <html lang="pt-BR"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="robots" content="noindex, nofollow">
        <title>{WebUtility.HtmlEncode(titulo)}</title><style>{EstiloPagina}</style></head>
        <body><header>EvolutTech · Atendimento</header>
        <main><div class="aviso"><h1>{WebUtility.HtmlEncode(titulo)}</h1><div>{WebUtility.HtmlEncode(texto)}</div></div></main>
        <footer>EvolutTech Sistemas</footer></body></html>
        """;

    private static string NomeArquivo(string titulo)
    {
        var invalidos = Path.GetInvalidFileNameChars();
        var nome = new string(titulo.Select(c => invalidos.Contains(c) ? '_' : c).ToArray()).Trim();
        return nome.Length == 0 ? "video" : nome.Length > 80 ? nome[..80] : nome;
    }
}
