using System.Net.WebSockets;

namespace EvolutCRM.Services;

/// <summary>
/// /ligacao/audio?p=PASSE — o navegador do atendente manda e recebe o áudio da ligação por aqui.
/// O HELP repassa para o serviço HelpLigacao (127.0.0.1), que nunca fica exposto para fora do servidor.
/// Áudio: PCM 16 bits, 16 kHz, mono, em mensagens binárias nos dois sentidos.
/// </summary>
public static class LigacaoAudioPonte
{
    public static void MapLigacaoAudio(this WebApplication app)
    {
        app.Map("/ligacao/audio", async (HttpContext http, LigacaoService ligacao) =>
        {
            if (!http.WebSockets.IsWebSocketRequest)
            {
                http.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            var passe = ligacao.ConsumirPasse(http.Request.Query["p"]);
            if (passe is null)
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            using var navegador = await http.WebSockets.AcceptWebSocketAsync();
            using var servico = new ClientWebSocket();
            servico.Options.SetRequestHeader("x-help-token", ligacao.TokenServico);
            servico.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
            try
            {
                var destino = new Uri($"{ligacao.UrlServico}/audio?instancia={passe.CodInstancia}&callId={Uri.EscapeDataString(passe.CallId)}");
                await servico.ConnectAsync(destino, cts.Token);
            }
            catch (Exception ex)
            {
                LogHelper.Log($"[LIGACAO] Áudio: não conectou no serviço ({passe.Usuario}, {passe.CallId}): {ex.Message}");
                await FecharAsync(navegador, WebSocketCloseStatus.EndpointUnavailable, "servico_indisponivel");
                return;
            }

            var ida = CopiarAsync(navegador, servico, cts);
            var volta = CopiarAsync(servico, navegador, cts);
            await Task.WhenAny(ida, volta);
            cts.Cancel();
            await FecharAsync(servico, WebSocketCloseStatus.NormalClosure, "fim");
            await FecharAsync(navegador, WebSocketCloseStatus.NormalClosure, "fim");
        });
    }

    private static async Task CopiarAsync(WebSocket de, WebSocket para, CancellationTokenSource cts)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (!cts.IsCancellationRequested && de.State == WebSocketState.Open && para.State == WebSocketState.Open)
            {
                var r = await de.ReceiveAsync(buffer, cts.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                await para.SendAsync(new ArraySegment<byte>(buffer, 0, r.Count), r.MessageType, r.EndOfMessage, cts.Token);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
    }

    private static async Task FecharAsync(WebSocket ws, WebSocketCloseStatus status, string motivo)
    {
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await ws.CloseAsync(status, motivo, t.Token);
            }
        }
        catch { /* já fechado */ }
    }
}

/// <summary>Por tela (circuito): o botão Ligar do ticket pede, o painel de ligação (no MainLayout) executa e abre o áudio.</summary>
public sealed class LigacaoTelaState
{
    public event Func<int, Task>? OnLigarTicket;
    public event Func<int, Task>? OnLigarCard;

    public async Task LigarAsync(int codTicket)
    {
        var h = OnLigarTicket;
        if (h is not null) await h(codTicket);
    }

    /// <summary>Botão "Ligar" do card do CRM.</summary>
    public async Task LigarCardAsync(int codCard)
    {
        var h = OnLigarCard;
        if (h is not null) await h(codCard);
    }
}
