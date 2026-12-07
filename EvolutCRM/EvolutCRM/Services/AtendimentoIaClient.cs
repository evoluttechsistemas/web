using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using EvolutCRM.Helpers;

namespace EvolutCRM.Services;

/// <summary>
/// Cliente da API do AtendimentoIA (resposta da IA para chamados).
/// O AtendimentoIA concentra a leitura de docs, insights aprovados, parâmetros e código-fonte do ERP;
/// o HELP só pergunta e mostra a resposta para o atendente revisar.
/// O token fica só no servidor (appsettings: AtendimentoIA:Url e AtendimentoIA:Token) e nunca vai para o navegador.
/// </summary>
public sealed class AtendimentoIaClient
{
    public const string NomeHttpClient = "AtendimentoIA";
    private static readonly TimeSpan ValidadeContinuacao = TimeSpan.FromHours(7.5);   // a API aceita por 8h

    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _config;

    // Continuação da conversa por ticket + atendente (a API devolve uma nova a cada resposta)
    private readonly ConcurrentDictionary<string, (string Valor, DateTime Expira)> _continuacoes = new();

    public AtendimentoIaClient(IHttpClientFactory http, IConfiguration config)
    {
        _http = http;
        _config = config;
    }

    private string Url => (_config["AtendimentoIA:Url"] ?? "").Trim().TrimEnd('/');
    private string Token => (_config["AtendimentoIA:Token"] ?? "").Trim();

    /// <summary>Ligado quando Url e Token estão no appsettings. Desligado = o painel usa a IA antiga do HELP.</summary>
    public bool Configurado =>
        Token.Length >= 32 &&
        Uri.TryCreate(Url, UriKind.Absolute, out var u) &&
        (u.Scheme == Uri.UriSchemeHttps || u.IsLoopback);

    private static string Chave(int codTicket, string usuario) => $"{codTicket}|{(usuario ?? "").Trim().ToLowerInvariant()}";

    public bool TemConversa(int codTicket, string usuario) =>
        _continuacoes.TryGetValue(Chave(codTicket, usuario), out var c) && c.Expira > DateTime.UtcNow;

    public void EsquecerConversa(int codTicket, string usuario) => _continuacoes.TryRemove(Chave(codTicket, usuario), out _);

    public const int MaxImagens = 2;   // limite da API do AtendimentoIA
    public const int MaxConversa = 11_000;   // a API aceita até 12.000 caracteres de conversa

    /// <param name="imagens">Prints em data URL (JPEG/PNG/WEBP, até 4 MB cada). O AtendimentoIA lê a tela e o erro.</param>
    /// <param name="conversa">Conversa do ticket (mais antiga primeiro). Vai como DADO: quem pergunta é o atendente.</param>
    public async Task<AtendimentoIaResposta> PerguntarAsync(int codTicket, string usuario, string pergunta, CancellationToken ct,
        IReadOnlyList<string>? imagens = null, string? conversa = null)
    {
        if (!Configurado)
            return AtendimentoIaResposta.Falha("O AtendimentoIA não está configurado (AtendimentoIA:Url e AtendimentoIA:Token).");

        pergunta = (pergunta ?? "").Trim();
        var prints = (imagens ?? Array.Empty<string>()).Where(i => !string.IsNullOrWhiteSpace(i)).Take(MaxImagens).ToList();
        if (pergunta.Length == 0 && prints.Count == 0) return AtendimentoIaResposta.Falha("Digite uma pergunta.");
        if (pergunta.Length > 2000) pergunta = pergunta[..2000];

        var chave = Chave(codTicket, usuario);
        string? continuacao = _continuacoes.TryGetValue(chave, out var c) && c.Expira > DateTime.UtcNow ? c.Valor : null;

        conversa = (conversa ?? "").Trim();
        if (conversa.Length > MaxConversa) conversa = "…" + conversa[^MaxConversa..];   // fica o fim (o mais recente)

        // Painel do atendente: rota /assistente (a IA fala com o ATENDENTE, não com o cliente).
        var rota = $"chamados/{codTicket}/assistente";
        var r = await EnviarAsync(rota, $"Ticket #{codTicket}", pergunta, continuacao, prints, ct, conversa);

        // Continuação expirada ou inválida: começa uma conversa nova com a mesma pergunta
        if (r.Status == HttpStatusCode.BadRequest && continuacao != null)
        {
            _continuacoes.TryRemove(chave, out _);
            continuacao = null;
            r = await EnviarAsync(rota, $"Ticket #{codTicket}", pergunta, null, prints, ct, conversa);
        }

        // AtendimentoIA ainda sem a rota nova (versão antiga publicada): usa a resposta ao cliente, como antes
        var modoAtendente = true;
        if (r.RotaInexistente)
        {
            LogHelper.Log($"[ATENDIMENTO-IA] Ticket #{codTicket} | rota /assistente não existe: publique o AtendimentoIA novo. Usando /respostas.");
            modoAtendente = false;
            rota = $"chamados/{codTicket}";
            r = await EnviarAsync(rota, $"Ticket #{codTicket}", pergunta, continuacao, prints, ct);
            if (r.Status == HttpStatusCode.BadRequest && continuacao != null)
            {
                _continuacoes.TryRemove(chave, out _);
                r = await EnviarAsync(rota, $"Ticket #{codTicket}", pergunta, null, prints, ct);
            }
        }

        if (r.Resposta != null)
        {
            r.Resposta.ModoAtendente = modoAtendente;
            if (!string.IsNullOrWhiteSpace(r.Resposta.Continuacao))
                _continuacoes[chave] = (r.Resposta.Continuacao!, DateTime.UtcNow + ValidadeContinuacao);
            LimparExpiradas();
            return r.Resposta;
        }
        return AtendimentoIaResposta.Falha(r.Erro ?? "Não foi possível falar com o AtendimentoIA.");
    }

    /// <summary>
    /// Botão "Gerar resposta IA": uma resposta avulsa para o cliente (ticket) ou para o lead (card),
    /// sem misturar com a conversa do painel da IA. Nada é enviado ao cliente: o texto vai para o campo de mensagem.
    /// </summary>
    public Task<AtendimentoIaResposta> GerarRespostaTicketAsync(int codTicket, string pergunta, IReadOnlyList<string>? imagens, CancellationToken ct) =>
        RespostaAvulsaAsync($"chamados/{codTicket}", $"Ticket #{codTicket}", pergunta, imagens, ct);

    public Task<AtendimentoIaResposta> GerarRespostaCardAsync(int codCard, string pergunta, IReadOnlyList<string>? imagens, CancellationToken ct) =>
        RespostaAvulsaAsync($"cards/{codCard}", $"Card #{codCard}", pergunta, imagens, ct);

    private async Task<AtendimentoIaResposta> RespostaAvulsaAsync(string rota, string rotulo, string pergunta,
        IReadOnlyList<string>? imagens, CancellationToken ct)
    {
        if (!Configurado)
            return AtendimentoIaResposta.Falha("O AtendimentoIA não está configurado (AtendimentoIA:Url e AtendimentoIA:Token).");
        pergunta = (pergunta ?? "").Trim();
        if (pergunta.Length > 2000) pergunta = pergunta[..2000];
        var prints = (imagens ?? Array.Empty<string>()).Where(i => !string.IsNullOrWhiteSpace(i)).Take(MaxImagens).ToList();
        if (pergunta.Length == 0 && prints.Count == 0) return AtendimentoIaResposta.Falha("Não há mensagem do cliente para responder.");
        var r = await EnviarAsync(rota, rotulo, pergunta, null, prints, ct);
        return r.Resposta ?? AtendimentoIaResposta.Falha(r.Erro ?? "Não foi possível falar com o AtendimentoIA.");
    }

    private async Task<(HttpStatusCode? Status, AtendimentoIaResposta? Resposta, string? Erro, bool RotaInexistente)> EnviarAsync(
        string rota, string rotulo, string pergunta, string? continuacao, IReadOnlyList<string> imagens, CancellationToken ct,
        string? conversa = null)
    {
        try
        {
            var client = _http.CreateClient(NomeHttpClient);
            // /assistente já é o endereço final; as outras rotas terminam em /respostas
            var caminho = rota.EndsWith("/assistente") ? rota : $"{rota}/respostas";
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{Url}/api/v1/help/{caminho}")
            {
                Content = JsonContent.Create(new
                {
                    pergunta, continuacao, imagens = imagens.Count > 0 ? imagens : null,
                    conversa = string.IsNullOrWhiteSpace(conversa) ? null : conversa
                })
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);

            using var resp = await client.SendAsync(req, ct);
            // Página HTML no lugar da API: a versão publicada não tem a API ou mandou para o login
            var tipo = resp.Content.Headers.ContentType?.MediaType ?? "";
            if ((int)resp.StatusCode is >= 300 and < 400 || (resp.IsSuccessStatusCode && !tipo.Contains("json", StringComparison.OrdinalIgnoreCase)))
            {
                var destino = resp.Headers.Location?.ToString() ?? "";
                LogHelper.Log($"[ATENDIMENTO-IA] {rotulo} | HTTP {(int)resp.StatusCode} | tipo={tipo} | destino={destino}");
                // AtendimentoIA antigo sem /assistente cai na página dele: usa /respostas como antes
                if (rota.EndsWith("/assistente")) return (resp.StatusCode, null, null, true);
                return (resp.StatusCode, null,
                    "O AtendimentoIA devolveu uma página em vez da API. A versão publicada pode não ter a API do HELP, " +
                    "ou ele está mandando para a tela de login.", false);
            }

            if (resp.IsSuccessStatusCode)
            {
                var dto = await resp.Content.ReadFromJsonAsync<AtendimentoIaResposta>(Json, ct);
                if (dto == null || string.IsNullOrWhiteSpace(dto.Resposta))
                    return (resp.StatusCode, null, "O AtendimentoIA não devolveu resposta. Tente perguntar de outro jeito.", false);
                dto.Ok = true;
                return (resp.StatusCode, dto, null, false);
            }

            var detalhe = await LerErroAsync(resp, ct);
            LogHelper.Log($"[ATENDIMENTO-IA] {rotulo} | HTTP {(int)resp.StatusCode} | {detalhe}");
            // 404 sem corpo de erro = a rota não existe nessa versão do AtendimentoIA (o "chamado não encontrado" vem com {erro})
            if (resp.StatusCode == HttpStatusCode.NotFound && string.IsNullOrWhiteSpace(detalhe) && rota.EndsWith("/assistente"))
                return (resp.StatusCode, null, null, true);
            var erro = resp.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "O AtendimentoIA recusou a credencial do HELP. Confira o AtendimentoIA:Token.",
                HttpStatusCode.NotFound => rota.StartsWith("cards/") ? "O AtendimentoIA não encontrou este card." : "O AtendimentoIA não encontrou este chamado.",
                HttpStatusCode.TooManyRequests => "O AtendimentoIA está atendendo outras perguntas agora. Tente de novo em alguns segundos.",
                HttpStatusCode.BadRequest => string.IsNullOrWhiteSpace(detalhe) ? "Pergunta recusada pelo AtendimentoIA." : detalhe,
                _ => "O AtendimentoIA não conseguiu responder agora. Tente novamente em instantes."
            };
            return (resp.StatusCode, null, erro, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException)
        {
            LogHelper.Log($"[ATENDIMENTO-IA] {rotulo} | tempo esgotado");
            return (null, null, "O AtendimentoIA demorou demais para responder. Tente novamente.", false);
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[ATENDIMENTO-IA] {rotulo} | {ex.GetType().Name}: {ex.Message}");
            return (null, null, "Não foi possível conectar ao AtendimentoIA. Confira se ele está no ar e o AtendimentoIA:Url.", false);
        }
    }

    private static async Task<string> LerErroAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var txt = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(txt)) return "";
            using var doc = JsonDocument.Parse(txt);
            foreach (var campo in new[] { "erro", "detail", "title" })
                if (doc.RootElement.TryGetProperty(campo, out var v) && v.ValueKind == JsonValueKind.String)
                    return v.GetString() ?? "";
            return "";
        }
        catch { return ""; }
    }

    private void LimparExpiradas()
    {
        if (_continuacoes.Count < 200) return;
        var agora = DateTime.UtcNow;
        foreach (var kv in _continuacoes.Where(k => k.Value.Expira <= agora).ToList())
            _continuacoes.TryRemove(kv.Key, out _);
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
}

public sealed class AtendimentoIaResposta
{
    [JsonIgnore] public bool Ok { get; set; }
    [JsonIgnore] public string Erro { get; set; } = "";

    public string? Resposta { get; set; }
    public string? PerguntaDeAcompanhamento { get; set; }
    public bool EvidenciasSuficientes { get; set; }
    /// <summary>A orientação veio só de atendimento anterior resolvido (insight aprovado): conferir a versão do cliente.</summary>
    public bool BaseadoEmCasoAnterior { get; set; }
    public string? Segmento { get; set; }
    public string? VersaoErp { get; set; }
    public string? Formato { get; set; }                 // texto | fluxo | imagem
    public List<string>? Passos { get; set; }
    public string? Imagem { get; set; }                  // imagem da tela (data URI), quando houver
    public string? AvisoDaImagem { get; set; }
    public List<AtendimentoIaVideo>? Videos { get; set; }
    public string? Continuacao { get; set; }

    /// <summary>Painel do atendente (/assistente): texto pronto para o cliente, quando o atendente pediu.</summary>
    public string? MensagemCliente { get; set; }
    /// <summary>Painel do atendente: notas técnicas internas (limitações, divergências, o que conferir).</summary>
    public string? NotasTecnicas { get; set; }
    /// <summary>A resposta veio da rota do atendente (false = versão antiga do AtendimentoIA, resposta ao cliente).</summary>
    [JsonIgnore] public bool ModoAtendente { get; set; }

    public static AtendimentoIaResposta Falha(string erro) => new() { Ok = false, Erro = erro };
}

public sealed class AtendimentoIaVideo
{
    public string? Titulo { get; set; }
    public string? Url { get; set; }
}
