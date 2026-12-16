using System.Net;
using System.Text.RegularExpressions;

namespace EvolutCRM.Services;

/// <summary>
/// Situação da SEFAZ pelo painel oficial de disponibilidade do Portal Nacional da NF-e.
/// O HELP lê a página no máximo uma vez a cada 5 minutos (o portal atualiza nesse ritmo) e responde do que guardou.
/// Verde = normal · Amarelo = instável (respostas lentas ou falhando) · Vermelho = fora do ar.
/// Observação: o painel é da NF-e (modelo 55); serve de termômetro da SEFAZ do estado também para a NFC-e.
/// </summary>
public static class SefazDisponibilidade
{
    public sealed record Status(string Uf, string Autorizador, string Nivel, string Texto, string? Verificacao, bool Contingencia);

    // O link da página muda (o "tipoConteudo" do fim troca); por isso o HELP pega o link atual na página principal do portal.
    private const string Principal = "https://www.nfe.fazenda.gov.br/portal/principal.aspx";
    private static string? _url;
    private static readonly HttpClient Http = CriarHttp();
    private static readonly SemaphoreSlim Trava = new(1, 1);
    private static Painel? _painel;

    // Autorizadores da NF-e por estado (os que não têm SEFAZ própria usam a virtual SVRS; MA usa a SVAN)
    private static readonly HashSet<string> Proprios = new(StringComparer.OrdinalIgnoreCase) { "AM", "BA", "GO", "MG", "MS", "MT", "PE", "PR", "RS", "SP" };
    private static readonly HashSet<string> Ufs = new(StringComparer.OrdinalIgnoreCase)
    { "AC","AL","AP","AM","BA","CE","DF","ES","GO","MA","MT","MS","MG","PA","PB","PR","PE","PI","RJ","RN","RS","RO","RR","SC","SP","SE","TO" };

    public static string AutorizadorDaUf(string uf) =>
        Proprios.Contains(uf) ? uf.ToUpperInvariant() : uf.Equals("MA", StringComparison.OrdinalIgnoreCase) ? "SVAN" : "SVRS";

    internal sealed record Linha(string Autorizador, string? Autorizacao, string? Retorno, string? StatusServico);
    internal sealed record Painel(DateTime LidoEm, Dictionary<string, Linha> Linhas, string? Verificacao, string ContingenciaTexto, bool Falhou);

    public static async Task<Status> DaUfAsync(string? ufInformada, CancellationToken ct)
    {
        var uf = (ufInformada ?? "").Trim().ToUpperInvariant();
        if (!Ufs.Contains(uf)) return new Status(uf, "", "desconhecido", "Estado do cliente não informado no cadastro", null, false);
        var autorizador = AutorizadorDaUf(uf);
        var painel = await PainelAsync(ct);
        var nome = autorizador == uf ? $"SEFAZ {uf}" : $"SEFAZ {uf} ({autorizador})";
        if (painel.Falhou || !painel.Linhas.TryGetValue(autorizador, out var l))
            return new Status(uf, autorizador, "desconhecido", $"{nome}: não foi possível consultar o portal agora", painel.Verificacao, false);

        var contingencia = Regex.IsMatch(painel.ContingenciaTexto, $@"\b{uf}\b");
        var nivel = Nivel(l);
        var texto = nivel switch
        {
            "verde" => $"{nome} normal",
            "amarelo" => $"{nome} instável",
            "vermelho" => $"{nome} fora do ar",
            _ => $"{nome}: situação não informada no portal"
        };
        return new Status(uf, autorizador, nivel, texto, painel.Verificacao, contingencia);
    }

    // Vermelho se a autorização ou o status do serviço estiverem fora; amarelo se algum serviço principal oscila
    internal static string Nivel(Linha l)
    {
        string?[] principais = { l.Autorizacao, l.Retorno, l.StatusServico };
        if (l.Autorizacao == "vermelho" || l.StatusServico == "vermelho") return "vermelho";
        if (principais.Any(c => c is "amarelo" or "vermelho")) return "amarelo";
        if (l.Autorizacao == "verde" || l.StatusServico == "verde") return "verde";
        return "desconhecido";
    }

    private static async Task<Painel> PainelAsync(CancellationToken ct)
    {
        var atual = _painel;
        if (atual != null && DateTime.UtcNow - atual.LidoEm < TimeSpan.FromMinutes(atual.Falhou ? 1 : 5)) return atual;
        await Trava.WaitAsync(ct);
        try
        {
            atual = _painel;
            if (atual != null && DateTime.UtcNow - atual.LidoEm < TimeSpan.FromMinutes(atual.Falhou ? 1 : 5)) return atual;
            try
            {
                using var prazo = CancellationTokenSource.CreateLinkedTokenSource(ct);
                prazo.CancelAfter(TimeSpan.FromSeconds(12));
                atual = _url != null ? Ler(await Http.GetStringAsync(_url, prazo.Token)) : null;
                if (atual == null || atual.Linhas.Count == 0)
                {
                    // link antigo ou primeira vez: procura o link "Consultar Disponibilidade" na página principal
                    var principal = await Http.GetStringAsync(Principal, prazo.Token);
                    var m = Regex.Match(principal, @"disponibilidade\.aspx\?[^""'<>\s]*tipoConteudo=[^""'<>\s]+", RegexOptions.IgnoreCase);
                    _url = new Uri(new Uri(Principal), m.Success ? WebUtility.HtmlDecode(m.Value) : "disponibilidade.aspx").ToString();
                    atual = Ler(await Http.GetStringAsync(_url, prazo.Token));
                }
                if (atual.Linhas.Count == 0)
                {
                    LogHelper.Log($"[SEFAZ] Página de disponibilidade lida, mas a tabela não foi reconhecida ({_url}).");
                    _url = null;
                    atual = atual with { Falhou = true };
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                LogHelper.Log($"[SEFAZ] Falha ao consultar a disponibilidade: {e.GetType().Name} {e.Message}");
                atual = new Painel(DateTime.UtcNow, new(), _painel?.Verificacao, "", true);
            }
            _painel = atual;
            return atual;
        }
        finally { Trava.Release(); }
    }

    /// <summary>Lê a tabela "Visão Geral de Disponibilidade dos Serviços" (bolinhas verde/amarela/vermelha).</summary>
    internal static Painel Ler(string html)
    {
        var linhas = new Dictionary<string, Linha>(StringComparer.OrdinalIgnoreCase);
        int iAut = 1, iRet = 2, iSts = 5;
        // só a tabela "Visão Geral" (a página tem outras tabelas de layout em volta)
        var tabela = html;
        var ini = html.IndexOf("gdvDisponibilidade", StringComparison.OrdinalIgnoreCase);
        if (ini < 0) ini = html.IndexOf("tabelaListagemDados", StringComparison.OrdinalIgnoreCase);
        if (ini >= 0)
        {
            var fim = html.IndexOf("</table>", ini, StringComparison.OrdinalIgnoreCase);
            tabela = html.Substring(ini, (fim > ini ? fim : html.Length) - ini);
        }
        foreach (Match tr in Regex.Matches(tabela, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.Singleline | RegexOptions.IgnoreCase))
        {
            var celulas = Regex.Matches(tr.Groups[1].Value, @"<t[dh]\b[^>]*>(.*?)</t[dh]>", RegexOptions.Singleline | RegexOptions.IgnoreCase)
                .Select(m => m.Groups[1].Value).ToList();
            if (celulas.Count < 3) continue;
            var textos = celulas.Select(Texto).ToList();
            if (textos[0].StartsWith("Autorizador", StringComparison.OrdinalIgnoreCase))
            {
                // cabeçalho: descobre em que coluna está cada serviço
                int Achar(Func<string, bool> f, int padrao) { var i = textos.FindIndex(t => f(t)); return i > 0 ? i : padrao; }
                iAut = Achar(t => t.StartsWith("Autoriza", StringComparison.OrdinalIgnoreCase), iAut);
                iRet = Achar(t => t.StartsWith("Retorno", StringComparison.OrdinalIgnoreCase), iRet);
                iSts = Achar(t => t.StartsWith("Status", StringComparison.OrdinalIgnoreCase), iSts);
                continue;
            }
            var nome = textos[0].Trim().ToUpperInvariant();
            if (nome.Length is < 2 or > 8 || !Regex.IsMatch(nome, @"^[A-Z\-]+$")) continue;
            string? Cor(int i) => i < celulas.Count ? CorDaCelula(celulas[i]) : null;
            linhas[nome] = new Linha(nome, Cor(iAut), Cor(iRet), Cor(iSts));
        }
        var texto = Texto(html);
        var ver = Regex.Match(texto, @"Última Verificação:\s*([0-9/]+\s+[0-9:]+)", RegexOptions.IgnoreCase);
        // trecho "Contingência Ativada na SVC-AN / SVC-RS" (lista os estados em contingência)
        var cont = string.Join(" ", Regex.Matches(texto, @"Contingência Ativada na SVC-(?:AN|RS)(.{0,300}?)(?=Contingência Agendada|Contingência Ativada|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)
            .Select(m => m.Groups[1].Value).Where(t => !t.Contains("Não há estados", StringComparison.OrdinalIgnoreCase)));
        return new Painel(DateTime.UtcNow, linhas, ver.Success ? ver.Groups[1].Value : null, cont, false);
    }

    private static string? CorDaCelula(string celula)
    {
        var m = Regex.Match(celula, @"(verde|amarel|vermelh)", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var c = m.Value.ToLowerInvariant();
        return c.StartsWith("verde") ? "verde" : c.StartsWith("amarel") ? "amarelo" : "vermelho";
    }

    private static string Texto(string html) =>
        WebUtility.HtmlDecode(Regex.Replace(Regex.Replace(html, @"<(script|style)\b.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase), "<[^>]+>", " "))
            .Replace('\u00a0', ' ').Trim() is var t ? Regex.Replace(t, @"\s+", " ") : "";

    private static HttpClient CriarHttp()
    {
        var h = new HttpClientHandler { AllowAutoRedirect = true, CookieContainer = new CookieContainer(), AutomaticDecompression = DecompressionMethods.All };
        var c = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) EvolutTechHelp/1.0");
        c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("pt-BR");
        return c;
    }
}
