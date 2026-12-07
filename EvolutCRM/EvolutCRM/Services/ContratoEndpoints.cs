using System.Net;

namespace EvolutCRM.Services;

/// <summary>
/// Ações da página pública do contrato. Ficam em endpoints (e não no Blazor) para gravar o IP e o
/// navegador reais da requisição do cliente — parte da prova da assinatura.
/// </summary>
public static class ContratoEndpoints
{
    public sealed record AssinarRequest(string? Nome, string? Documento, string? Codigo, bool Aceite);

    public static void MapContratoEndpoints(this WebApplication app)
    {
        var g = app.MapGroup("/api/contratos/publico/{token}").AllowAnonymous();

        g.MapPost("/visualizado", async (string token, HttpContext http, ContratoService contratos) =>
        {
            await contratos.RegistrarVisualizacaoAsync(token, Ip(http), Navegador(http));
            return Results.Ok();
        });

        g.MapPost("/codigo", async (string token, HttpContext http, ContratoService contratos) =>
            Results.Ok(await contratos.EnviarCodigoAsync(token, Ip(http), Navegador(http))));

        g.MapPost("/assinar", async (string token, AssinarRequest req, HttpContext http, ContratoService contratos) =>
            Results.Ok(await contratos.AssinarAsync(token, req.Nome, req.Documento, req.Codigo, req.Aceite, Ip(http), Navegador(http))));
    }

    private static string? Ip(HttpContext http)
    {
        var ip = http.Connection.RemoteIpAddress;
        if (ip == null) return null;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var texto = ip.ToString();
        // Se um dia houver proxy na frente, guarda também o IP que ele informou
        var xff = http.Request.Headers["X-Forwarded-For"].ToString();
        return string.IsNullOrWhiteSpace(xff) || xff == texto ? texto : $"{texto} (xff {xff})";
    }

    private static string? Navegador(HttpContext http) => http.Request.Headers.UserAgent.ToString();
}
