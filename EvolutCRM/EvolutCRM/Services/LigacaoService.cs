using System.Collections.Concurrent;
using System.Data;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EvolutCRM.Helpers;
using EvolutCRM.Models;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

/// <summary>
/// Ligações de voz do WhatsApp no HELP.
/// Conversa com o serviço HelpLigacao (Node, separado do BaileysHelp) por ws://127.0.0.1 (appsettings → Ligacao:Url / Ligacao:Token).
///
/// Regras:
/// - Cliente ligou e o ticket aberto dele tem responsável com o HELP aberto: toca só para o responsável.
///   Sem responsável (ou responsável sem o HELP aberto / já em outra ligação): toca para todos da empresa.
/// - O primeiro que atender fica com a ligação; para os outros a chamada some na hora.
/// - Toda ligação fica em dbo.TicketLigacao e vira uma nota interna no ticket.
/// </summary>
public class LigacaoService : BackgroundService
{
    private readonly string _conn;
    private readonly string _url;
    private readonly string _token;

    private readonly ConcurrentDictionary<string, LigacaoChamada> _chamadas = new();
    private readonly ConcurrentDictionary<int, LigacaoSessao> _sessoes = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendentes = new();
    private readonly ConcurrentDictionary<Guid, (string Usuario, int CodEmp)> _telas = new();
    private readonly ConcurrentDictionary<string, LigacaoPasseAudio> _passes = new();
    private readonly ConcurrentDictionary<int, int> _empresaDaInstancia = new();
    // Eventos que chegam antes do HELP registrar a ligação feita (o serviço responde o "ligar" depois do primeiro estado)
    private readonly ConcurrentDictionary<string, List<JsonElement>> _orfaos = new();

    private readonly SemaphoreSlim _envio = new(1, 1);
    private ClientWebSocket? _ws;
    private bool _avisouDesligado;
    private readonly string _nomeServico;
    private readonly SemaphoreSlim _reinicio = new(1, 1);

    public LigacaoService(IConfiguration cfg)
    {
        _conn = cfg.GetConnectionString("Connection")!;
        _url = (cfg["Ligacao:Url"] ?? "ws://127.0.0.1:3340").TrimEnd('/');
        _token = cfg["Ligacao:Token"] ?? "";
        _nomeServico = (cfg["Ligacao:ServicoWindows"] ?? "HelpLigacao").Trim();
        Habilitado = !string.IsNullOrWhiteSpace(_token) &&
                     !string.Equals(cfg["Ligacao:Habilitado"], "false", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Ligação configurada no appsettings (Ligacao:Token).</summary>
    public bool Habilitado { get; }
    /// <summary>O serviço HelpLigacao está conectado agora.</summary>
    public bool ServicoConectado { get; private set; }

    public event Action<LigacaoEvento>? OnEvento;

    // ============================================================ serviço do Windows (botão na tela Conexões)

    /// <summary>Reinício do serviço em andamento (a tela mostra "Reiniciando…").</summary>
    public bool Reiniciando => _reinicio.CurrentCount == 0;

    /// <summary>
    /// Para e sobe de novo o serviço do Windows do HelpLigacao (mesmo esquema do BaileysHelp: sc.exe),
    /// e espera o HELP reconectar nele. Precisa da permissão do pool do IIS no serviço (sc sdset), como no BaileysHelp.
    /// Devolve "" quando deu certo ou o motivo do problema.
    /// </summary>
    public async Task<string> ReiniciarServicoAsync(string usuario)
    {
        if (!await _reinicio.WaitAsync(0)) return "O serviço de ligações já está sendo reiniciado.";
        try
        {
            LogHelper.Log($"[LIGACAO] {usuario} pediu para reiniciar o serviço {_nomeServico}.");
            var consulta = Sc($"query \"{_nomeServico}\"");
            if (consulta.Contains("1060")) return $"O serviço \"{_nomeServico}\" não existe neste servidor.";
            if (SemPermissao(consulta)) return SemPermissaoMsg;

            if (!consulta.Contains("STOPPED"))
            {
                var parada = Sc($"stop \"{_nomeServico}\"");
                if (SemPermissao(parada)) return SemPermissaoMsg;
                for (var i = 0; i < 30 && !Sc($"query \"{_nomeServico}\"").Contains("STOPPED"); i++) await Task.Delay(1000);
            }

            var inicio = Sc($"start \"{_nomeServico}\"");
            if (SemPermissao(inicio)) return SemPermissaoMsg;

            // O HELP reconecta sozinho em até 5 s depois que o serviço sobe
            for (var i = 0; i < 45; i++)
            {
                await Task.Delay(1000);
                if (ServicoConectado)
                {
                    LogHelper.Log($"[LIGACAO] Serviço {_nomeServico} reiniciado por {usuario}.");
                    return "";
                }
            }
            return $"O serviço foi iniciado mas ainda não respondeu. Se continuar fora do ar, veja o log em C:\\HelpLigacao\\logs.";
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[LIGACAO] Falha ao reiniciar o serviço {_nomeServico}: {ex.Message}");
            return "Não foi possível reiniciar o serviço de ligações: " + ex.Message;
        }
        finally
        {
            _reinicio.Release();
            Notificar("servico");
        }
    }

    private const string SemPermissaoMsg =
        "O HELP não tem permissão para reiniciar o serviço de ligações no Windows (é a mesma permissão já dada ao BaileysHelp).";

    private static bool SemPermissao(string saida) =>
        System.Text.RegularExpressions.Regex.IsMatch(saida, @"(FAILED|FALHA)\s+5:", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static string Sc(string argumentos)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("sc", argumentos)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var saida = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        if (!p.WaitForExit(10000)) try { p.Kill(); } catch { }
        return saida;
    }

    // ============================================================ consultas para as telas

    public IReadOnlyList<LigacaoSessao> Sessoes => _sessoes.Values.OrderBy(s => s.Instancia).ToList();

    public LigacaoSessao? Sessao(int codInstancia) => _sessoes.TryGetValue(codInstancia, out var s) ? s : null;

    public bool InstanciaDisponivel(int codInstancia) =>
        ServicoConectado && Sessao(codInstancia)?.Status == "conectado";

    /// <summary>Motivo para o botão Ligar ficar desabilitado (vazio = pode ligar).</summary>
    public string MotivoSemLigacao(int? codInstancia)
    {
        if (!Habilitado) return "Ligações não configuradas no HELP (appsettings → Ligacao).";
        if (!ServicoConectado) return "O serviço de ligações está fora do ar.";
        if (codInstancia is null or 0)
        {
            // Ticket aberto pelo HELP ainda sem conexão gravada: o LigarAsync descobre a conexão
            // (mesma regra do envio de mensagens: última mensagem do ticket ou a única conexão de Suporte)
            return _sessoes.Values.Any(x => x.Status == "conectado")
                ? ""
                : "Ligações não ativadas (Conexões WhatsApp → Ativar ligações).";
        }
        var s = Sessao(codInstancia.Value);
        if (s is null) return "Ligações não ativadas para esta conexão (Conexões WhatsApp → Ativar ligações).";
        if (s.Status != "conectado") return "O WhatsApp de ligações desta conexão não está conectado.";
        return "";
    }

    public LigacaoChamada? ChamadaDoUsuario(string usuario)
    {
        var u = Norm(usuario);
        return _chamadas.Values.FirstOrDefault(c => c.EmCurso && Norm(c.Atendente) == u);
    }

    public LigacaoChamada? Chamada(string callId) => _chamadas.TryGetValue(callId, out var c) ? c : null;

    /// <summary>Marca na lista da equipe quem está em ligação agora (atendeu ou está ligando). Só exibição.</summary>
    public void MarcarEmLigacao(IEnumerable<EquipeMembroModel> membros, int codEmp)
    {
        var emCurso = _chamadas.Values
            .Where(c => c.EmCurso && c.CodEmp == codEmp && !string.IsNullOrWhiteSpace(c.Atendente))
            .GroupBy(c => Norm(c.Atendente))
            .ToDictionary(g => g.Key, g => g.Min(c => c.ConectadaEm ?? c.Inicio));
        foreach (var m in membros)
        {
            if (emCurso.TryGetValue(Norm(m.Usuario), out var desde)) { m.EmLigacao = true; m.LigacaoDesde = desde; }
            else { m.EmLigacao = false; m.LigacaoDesde = null; }
        }
    }

    /// <summary>Ligações recebidas que devem estar tocando na tela deste usuário agora.</summary>
    public List<LigacaoChamada> TocandoPara(string usuario, int codEmp)
    {
        var u = Norm(usuario);
        if (ChamadaDoUsuario(u) is not null) return new();
        return _chamadas.Values
            .Where(c => c.Recebida && c.Pronta && c.Estado == "tocando" && c.CodEmp == codEmp
                        && !c.Ignoraram.ContainsKey(u)
                        && (c.ParaTodos || c.Destinatarios.Contains(u, StringComparer.OrdinalIgnoreCase)))
            .OrderBy(c => c.Inicio)
            .ToList();
    }

    // ============================================================ presença (quem está com o HELP aberto)

    public Guid RegistrarTela(string usuario, int codEmp)
    {
        var id = Guid.NewGuid();
        _telas[id] = (Norm(usuario), codEmp);
        return id;
    }

    public void RemoverTela(Guid id) => _telas.TryRemove(id, out _);

    private bool TemTela(string usuario, int codEmp)
    {
        var u = Norm(usuario);
        return _telas.Values.Any(t => t.Usuario == u && t.CodEmp == codEmp);
    }

    // ============================================================ passe do áudio

    public string EmitirPasse(string callId, int codInstancia, string usuario)
    {
        var agora = DateTime.UtcNow;
        foreach (var p in _passes.Where(x => x.Value.ExpiraEm < agora).ToList()) _passes.TryRemove(p.Key, out _);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _passes[token] = new LigacaoPasseAudio(callId, codInstancia, Norm(usuario), agora.AddMinutes(2));
        return token;
    }

    /// <summary>Novo passe para reabrir o áudio (rede caiu): só para quem está na ligação.</summary>
    public string? NovoPasse(string callId, string usuario)
    {
        var c = Chamada(callId);
        if (c is null || !c.EmCurso || Norm(c.Atendente) != Norm(usuario)) return null;
        return EmitirPasse(callId, c.CodInstancia, usuario);
    }

    /// <summary>Usa (e invalida) o passe. A ligação precisa continuar em curso e ser do mesmo usuário.</summary>
    public LigacaoPasseAudio? ConsumirPasse(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || !_passes.TryRemove(token, out var p)) return null;
        if (p.ExpiraEm < DateTime.UtcNow) return null;
        var c = Chamada(p.CallId);
        if (c is null || !c.EmCurso || Norm(c.Atendente) != p.Usuario) return null;
        return p;
    }

    public string UrlServico => _url;
    public string TokenServico => _token;

    // ============================================================ ações das telas

    public async Task<(bool Ok, string Erro, LigacaoChamada? Chamada, string Passe)> LigarAsync(int codTicket, string usuario, int codEmp)
    {
        var u = Norm(usuario);
        if (!ServicoConectado) return (false, "O serviço de ligações está fora do ar.", null, "");
        if (ChamadaDoUsuario(u) is not null) return (false, "Você já está em uma ligação.", null, "");

        var t = await CarregarTicketAsync(codTicket, codEmp);
        if (t is null) return (false, "Ticket não encontrado.", null, "");
        return await LigarNumeroAsync(u, codEmp, t.Value.Telefone, t.Value.CodInstancia, codTicket, 0,
            t.Value.CodCliente, t.Value.NomeCliente, t.Value.Responsavel, "ticket");
    }

    /// <summary>Botão Ligar do card do CRM (comercial): mesma ligação do ticket, registrada no histórico do card.</summary>
    public async Task<(bool Ok, string Erro, LigacaoChamada? Chamada, string Passe)> LigarCardAsync(int codCard, string usuario, int codEmp)
    {
        var u = Norm(usuario);
        if (!ServicoConectado) return (false, "O serviço de ligações está fora do ar.", null, "");
        if (ChamadaDoUsuario(u) is not null) return (false, "Você já está em uma ligação.", null, "");

        var k = await CarregarCardAsync(codCard, codEmp);
        if (k is null) return (false, "Card não encontrado.", null, "");
        return await LigarNumeroAsync(u, codEmp, k.Value.Telefone, k.Value.CodInstancia, 0, codCard,
            k.Value.CodCliente, k.Value.NomeCliente, k.Value.Responsavel, "card");
    }

    private async Task<(bool Ok, string Erro, LigacaoChamada? Chamada, string Passe)> LigarNumeroAsync(
        string u, int codEmp, string telefone, int? codInstancia, int codTicket, int codCard,
        int codCliente, string nomeCliente, string responsavel, string origem)
    {
        var tel = SoDigitos(telefone);
        if (tel.Length < 10) return (false, $"Este {origem} não tem telefone de WhatsApp.", null, "");

        if (codInstancia is null or 0)
            return (false, $"Não deu para saber por qual conexão de WhatsApp ligar para este {origem}. Mande uma mensagem ao cliente primeiro.", null, "");
        var motivo = MotivoSemLigacao(codInstancia);
        if (motivo.Length > 0) return (false, motivo, null, "");
        var inst = codInstancia.Value;

        var ocupada = _chamadas.Values.FirstOrDefault(c => c.CodInstancia == inst && c.EmCurso);
        if (ocupada is not null)
            return (false, $"Este número de WhatsApp já está em uma ligação{(string.IsNullOrEmpty(ocupada.Atendente) ? "" : $" ({ocupada.Atendente})")}.", null, "");

        string callId;
        try
        {
            var r = await EnviarComandoAsync(new { t = "ligar", instancia = inst, numero = tel });
            callId = r.GetProperty("callId").GetString() ?? "";
        }
        catch (Exception ex)
        {
            return (false, ex.Message, null, "");
        }

        var c = new LigacaoChamada
        {
            CallId = callId,
            CodInstancia = inst,
            CodEmp = codEmp,
            Recebida = false,
            Telefone = tel,
            CodTicket = codTicket,
            CodCard = codCard,
            CodCliente = codCliente,
            NomeCliente = nomeCliente,
            Responsavel = responsavel,
            Setor = await NomeDaInstanciaAsync(inst),
            Atendente = u,
            Destinatarios = new() { u },
            Estado = "chamando",
            Pronta = true
        };
        _chamadas[callId] = c;
        c.Preparacao = RegistrarInicioAsync(c);
        LogHelper.Log($"[LIGACAO] {u} ligou para {tel} ({(codCard > 0 ? $"card #{codCard}" : $"ticket #{codTicket}")}, instância {inst}) {callId}");

        if (_orfaos.TryRemove(callId, out var pendentes))
            foreach (var ev in pendentes) Processar(ev);

        Notificar("atualizada", c);
        return (true, "", c, EmitirPasse(callId, inst, u));
    }

    public async Task<(bool Ok, string Erro, string Passe)> AtenderAsync(string callId, string usuario)
    {
        var u = Norm(usuario);
        var c = Chamada(callId);
        if (c is null || c.Encerrada) return (false, "Essa ligação já terminou.", "");
        if (ChamadaDoUsuario(u) is { } outra && outra.CallId != callId) return (false, "Você já está em outra ligação.", "");
        if (!c.ParaTodos && !c.Destinatarios.Contains(u, StringComparer.OrdinalIgnoreCase))
            return (false, $"Essa ligação está tocando só para {c.Responsavel}, o responsável pelo ticket.", "");

        lock (c)
        {
            if (!string.IsNullOrEmpty(c.Atendente))
                return (false, Norm(c.Atendente) == u ? "Você já atendeu essa ligação." : $"{c.Atendente} já atendeu essa ligação.", "");
            if (c.Estado != "tocando") return (false, "Essa ligação não está mais tocando.", "");
            c.Atendente = u;
            c.Estado = "conectando";
        }

        try
        {
            await EnviarComandoAsync(new { t = "atender", instancia = c.CodInstancia, callId });
        }
        catch (Exception ex)
        {
            lock (c)
            {
                if (Norm(c.Atendente) == u && c.Estado == "conectando")
                {
                    c.Atendente = "";
                    c.Estado = c.Encerrada ? c.Estado : "tocando";
                }
            }
            Notificar("atualizada", c);
            return (false, ex.Message, "");
        }

        LogHelper.Log($"[LIGACAO] {u} atendeu {LigacaoFormato.Telefone(c.Telefone)} (ticket #{c.CodTicket}) {callId}");
        _ = AtualizarRegistroAsync(c, "EM_ANDAMENTO");
        Notificar("atendida", c);
        return (true, "", EmitirPasse(callId, c.CodInstancia, u));
    }

    /// <summary>
    /// Tocando só para o responsável: recusa de verdade (o cliente vê como recusada).
    /// Tocando para todos: só some da tela de quem clicou; continua tocando para os outros.
    /// </summary>
    public async Task RecusarAsync(string callId, string usuario)
    {
        var u = Norm(usuario);
        var c = Chamada(callId);
        if (c is null || c.Estado != "tocando") return;

        if (c.ParaTodos)
        {
            c.Ignoraram.TryAdd(u, 0);
            Notificar("atualizada", c);
            return;
        }

        c.RecusadaPor = u;
        try { await EnviarComandoAsync(new { t = "recusar", instancia = c.CodInstancia, callId }); }
        catch (Exception ex) { LogHelper.Log($"[LIGACAO] Falha ao recusar {callId}: {ex.Message}"); }
    }

    public async Task DesligarAsync(string callId, string usuario)
    {
        var c = Chamada(callId);
        if (c is null || c.Encerrada) return;
        if (Norm(c.Atendente) != Norm(usuario)) return;
        try { await EnviarComandoAsync(new { t = "desligar", instancia = c.CodInstancia, callId }); }
        catch (Exception ex)
        {
            LogHelper.Log($"[LIGACAO] Falha ao desligar {callId}: {ex.Message}");
            // Serviço não respondeu: encerra no HELP para não prender o atendente
            await EncerrarAsync(callId, "falha_ao_desligar");
        }
    }

    public async Task MutarAsync(string callId, string usuario, bool mutar)
    {
        var c = Chamada(callId);
        if (c is null || !c.EmCurso || Norm(c.Atendente) != Norm(usuario)) return;
        c.Mutado = mutar;
        try { await EnviarComandoAsync(new { t = "mutar", instancia = c.CodInstancia, callId, valor = mutar }); }
        catch { /* o navegador também para de mandar o microfone */ }
        Notificar("atualizada", c);
    }

    public async Task<string> AtivarSessaoAsync(int codInstancia, string nome)
    {
        try { await EnviarComandoAsync(new { t = "conectar", instancia = codInstancia, nome }); return ""; }
        catch (Exception ex) { return ex.Message; }
    }

    public async Task<string> DesativarSessaoAsync(int codInstancia)
    {
        try { await EnviarComandoAsync(new { t = "desconectar", instancia = codInstancia }); return ""; }
        catch (Exception ex) { return ex.Message; }
    }

    // ============================================================ conexão com o serviço

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await GarantirTabelaAsync(); }
        catch (Exception ex) { LogHelper.Log($"[LIGACAO] Não criou a tabela TicketLigacao: {ex.Message}"); }

        if (!Habilitado)
        {
            LogHelper.Log("[LIGACAO] Desligado: falta Ligacao:Token no appsettings.");
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("x-help-token", _token);
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            try
            {
                await ws.ConnectAsync(new Uri(_url + "/controle"), stoppingToken);
                _ws = ws;
                ServicoConectado = true;
                _avisouDesligado = false;
                LogHelper.Log("[LIGACAO] Conectado ao serviço HelpLigacao.");
                Notificar("servico");
                await ReceberAsync(ws, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (!_avisouDesligado)
                {
                    LogHelper.Log($"[LIGACAO] Serviço HelpLigacao indisponível ({_url}): {ex.Message}");
                    _avisouDesligado = true;
                }
            }
            finally
            {
                var estava = ServicoConectado;
                ServicoConectado = false;
                _ws = null;
                foreach (var p in _pendentes) p.Value.TrySetException(new InvalidOperationException("O serviço de ligações desconectou."));
                _pendentes.Clear();
                foreach (var c in _chamadas.Values.Where(c => !c.Encerrada).ToList())
                    await EncerrarAsync(c.CallId, "servico_caiu");
                _sessoes.Clear();
                if (estava)
                {
                    LogHelper.Log("[LIGACAO] Desconectado do serviço HelpLigacao.");
                    Notificar("servico");
                }
            }

            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ReceberAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await ws.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);

            try
            {
                using var doc = JsonDocument.Parse(ms.ToArray());
                Processar(doc.RootElement.Clone());
            }
            catch (Exception ex)
            {
                LogHelper.Log($"[LIGACAO] Mensagem inválida do serviço: {ex.Message}");
            }
        }
    }

    private async Task<JsonElement> EnviarComandoAsync(object comando)
    {
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open) throw new InvalidOperationException("O serviço de ligações está fora do ar.");

        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendentes[id] = tcs;

        var json = JsonSerializer.SerializeToElement(comando);
        var dict = json.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value);
        dict["id"] = id;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(dict);

        await _envio.WaitAsync();
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { _envio.Release(); }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var reg = cts.Token.Register(() => tcs.TrySetException(new TimeoutException("O serviço de ligações não respondeu.")));
        try { return await tcs.Task; }
        finally { _pendentes.TryRemove(id, out _); }
    }

    private void Processar(JsonElement m)
    {
        var tipo = Str(m, "t");
        switch (tipo)
        {
            case "resposta":
                if (_pendentes.TryGetValue(Str(m, "id"), out var tcs))
                {
                    if (m.TryGetProperty("ok", out var ok) && ok.GetBoolean())
                        tcs.TrySetResult(m.TryGetProperty("dados", out var d) ? d.Clone() : default);
                    else
                        tcs.TrySetException(new InvalidOperationException(Str(m, "erro") is { Length: > 0 } e ? e : "Falha no serviço de ligações."));
                }
                break;

            case "sessoes":
                AtualizarSessoes(m);
                break;

            case "recebida":
                _ = TratarRecebidaAsync(Int(m, "instancia"), Str(m, "callId"), Str(m, "jid"), Str(m, "telefone"));
                break;

            case "estado":
            {
                var callId = Str(m, "callId");
                if (!_chamadas.TryGetValue(callId, out var c)) { GuardarOrfao(callId, m); break; }
                var estado = Str(m, "estado");
                if (c.Encerrada || c.Estado == "celular") break;
                switch (estado)
                {
                    case "ringing": if (!c.Recebida) c.Estado = "chamando"; break;
                    case "connecting": if (!c.Recebida || !string.IsNullOrEmpty(c.Atendente)) c.Estado = "conectando"; break;
                    case "active":
                        c.Estado = "ativa";
                        c.ConectadaEm ??= DateTime.Now;
                        break;
                }
                Notificar("atualizada", c);
                break;
            }

            case "atendida_celular":
            {
                if (!_chamadas.TryGetValue(Str(m, "callId"), out var c) || c.Encerrada) break;
                lock (c)
                {
                    if (!string.IsNullOrEmpty(c.Atendente)) break;   // já atendida no HELP
                    c.Estado = "celular";
                    c.Atendente = "";
                }
                Notificar("atendida", c);
                break;
            }

            case "encerrada":
            {
                var callId = Str(m, "callId");
                if (!_chamadas.ContainsKey(callId)) { GuardarOrfao(callId, m); break; }
                _ = EncerrarAsync(callId, Str(m, "motivo"));
                break;
            }

            case "ocupado":
                _ = RegistrarOcupadoAsync(Int(m, "instancia"), Str(m, "telefone"));
                break;

            case "erro":
                LogHelper.Log($"[LIGACAO] Serviço: {Str(m, "msg")} (instância {Int(m, "instancia")})");
                break;
        }
    }

    private void GuardarOrfao(string callId, JsonElement m)
    {
        if (string.IsNullOrEmpty(callId)) return;
        var lista = _orfaos.GetOrAdd(callId, _ => new List<JsonElement>());
        lock (lista) lista.Add(m.Clone());
        // Ninguém reclamou em 1 min: descarta
        _ = Task.Delay(TimeSpan.FromMinutes(1)).ContinueWith(_ => _orfaos.TryRemove(callId, out List<JsonElement>? _));
    }

    private void AtualizarSessoes(JsonElement m)
    {
        if (!m.TryGetProperty("lista", out var lista) || lista.ValueKind != JsonValueKind.Array) return;
        var vistas = new HashSet<int>();
        foreach (var s in lista.EnumerateArray())
        {
            var inst = Int(s, "instancia");
            vistas.Add(inst);
            _sessoes[inst] = new LigacaoSessao
            {
                Instancia = inst,
                Nome = Str(s, "nome"),
                Status = Str(s, "status"),
                Numero = Str(s, "numero"),
                Qr = s.TryGetProperty("qr", out var qr) && qr.ValueKind == JsonValueKind.String ? qr.GetString() : null,
                Erro = Str(s, "erro"),
                EmLigacao = s.TryGetProperty("emLigacao", out var el) && el.ValueKind == JsonValueKind.True
            };
        }
        foreach (var k in _sessoes.Keys.Where(k => !vistas.Contains(k)).ToList()) _sessoes.TryRemove(k, out _);
        Notificar("sessoes");
    }

    // ============================================================ ligação recebida

    private async Task TratarRecebidaAsync(int inst, string callId, string jid, string telefone)
    {
        if (string.IsNullOrEmpty(callId) || _chamadas.ContainsKey(callId)) return;
        var c = new LigacaoChamada
        {
            CallId = callId,
            CodInstancia = inst,
            Recebida = true,
            Telefone = SoDigitos(telefone),
            Jid = jid,
            Estado = "tocando"
        };
        var pronta = new TaskCompletionSource();
        c.Preparacao = pronta.Task;
        _chamadas[callId] = c;

        try
        {
            c.CodEmp = await EmpresaDaInstanciaAsync(inst);
            c.Setor = await NomeDaInstanciaAsync(inst);
            if (c.Telefone.Length >= 10)
            {
                var t = await BuscarTicketAbertoAsync(c.Telefone, c.CodEmp);
                if (t is not null)
                {
                    c.CodTicket = t.Value.Codigo;
                    c.CodCliente = t.Value.CodCliente;
                    c.NomeCliente = t.Value.NomeCliente;
                    c.Responsavel = t.Value.Responsavel;
                }
                else
                {
                    var cli = await BuscarClientePorTelefoneAsync(c.Telefone, c.CodEmp);
                    if (cli is not null) { c.CodCliente = cli.Value.Codigo; c.NomeCliente = cli.Value.Nome; }

                    // Sem ticket aberto: abre um (ou reabre o finalizado há menos de 24h), igual a uma mensagem
                    // do cliente. Ligação também é interação: entra na fila (NOVO) e toca para todos.
                    var aberto = await AbrirTicketDaLigacaoAsync(c.Telefone, inst, c.CodEmp);
                    if (aberto is not null)
                    {
                        c.CodTicket = aberto.Value.Codigo;
                        if (aberto.Value.CodCliente > 0)
                        {
                            c.CodCliente = aberto.Value.CodCliente;
                            if (aberto.Value.NomeCliente.Length > 0) c.NomeCliente = aberto.Value.NomeCliente;
                        }
                        c.Responsavel = "";
                        LogHelper.Log($"[LIGACAO] {(aberto.Value.Reaberto ? "Reaberto" : "Aberto")} o ticket #{c.CodTicket} para a ligação de {LigacaoFormato.Telefone(c.Telefone)}");
                    }
                }
            }

            // Responsável com o HELP aberto e livre: só ele. Senão: todos.
            if (c.Responsavel.Length > 0 && TemTela(c.Responsavel, c.CodEmp) && ChamadaDoUsuario(c.Responsavel) is null)
            {
                c.ParaTodos = false;
                c.Destinatarios = new() { c.Responsavel };
            }
            else
            {
                c.ParaTodos = true;
                c.Destinatarios = _telas.Values.Where(t => t.CodEmp == c.CodEmp).Select(t => t.Usuario).Distinct().ToList();
            }

            await RegistrarInicioAsync(c);
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[LIGACAO] Erro ao preparar a ligação recebida {callId}: {ex.Message}");
            c.ParaTodos = true;
        }
        finally
        {
            c.Pronta = true;
            pronta.TrySetResult();
        }

        LogHelper.Log($"[LIGACAO] Recebida de {LigacaoFormato.Telefone(c.Telefone)} (ticket #{c.CodTicket}) → " +
                      (c.ParaTodos ? "todos" : c.Responsavel) + $" {callId}");
        if (!c.Encerrada) Notificar("recebida", c);
    }

    // ============================================================ fim da ligação

    private async Task EncerrarAsync(string callId, string motivo)
    {
        if (!_chamadas.TryGetValue(callId, out var c)) return;
        try { await c.Preparacao; } catch { }

        lock (c)
        {
            if (c.Encerrada) return;
            c.Fim = DateTime.Now;
            c.Motivo = motivo;
            c.Situacao = CalcularSituacao(c, motivo);
            c.Estado = "encerrada";
        }

        LogHelper.Log($"[LIGACAO] Encerrada {callId}: {c.Situacao} ({motivo}) {LigacaoFormato.Duracao(c.SegundosConectada)}");
        try
        {
            await AtualizarRegistroAsync(c, c.Situacao);
            await InserirNotaNoTicketAsync(c);
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[LIGACAO] Erro ao gravar o fim da ligação {callId}: {ex.Message}");
        }

        Notificar("encerrada", c);
        _ = Task.Delay(TimeSpan.FromMinutes(2)).ContinueWith(_ => _chamadas.TryRemove(callId, out LigacaoChamada? _));
    }

    private static string CalcularSituacao(LigacaoChamada c, string motivo)
    {
        if (c.Recebida)
        {
            if (c.Estado == "celular" || motivo == "atendida_no_celular") return "ATENDIDA_CELULAR";
            if (c.ConectadaEm is not null) return "ATENDIDA";
            if (!string.IsNullOrEmpty(c.RecusadaPor) || motivo == "recusada") return "RECUSADA";
            if (motivo == "recusada_no_celular") return "RECUSADA_CELULAR";
            if (!string.IsNullOrEmpty(c.Atendente)) return "FALHOU";
            return "PERDIDA";
        }

        if (c.ConectadaEm is not null) return "ATENDIDA";
        return motivo switch
        {
            "cliente_recusou" or "declined" => "RECUSADA",
            "nao_atendeu" or "timeout" => "NAO_ATENDIDA",
            "busy" => "OCUPADO",
            "cancelada" => "CANCELADA",
            "servico_caiu" or "falha_conexao" or "failed" => "FALHOU",
            _ => "NAO_ATENDIDA"
        };
    }

    public static string TextoNota(LigacaoChamada c)
    {
        var quem = c.Atendente;
        var dur = LigacaoFormato.Duracao(c.SegundosConectada);
        if (c.Recebida)
        {
            return c.Situacao switch
            {
                "ATENDIDA" => $"📞 Ligação recebida do cliente · atendida por {quem} · duração {dur}",
                "ATENDIDA_CELULAR" => "📞 Ligação recebida do cliente · atendida no celular",
                "RECUSADA" => $"📞 Ligação do cliente recusada por {(string.IsNullOrEmpty(c.RecusadaPor) ? "atendente" : c.RecusadaPor)}",
                "RECUSADA_CELULAR" => "📞 Ligação do cliente recusada no celular",
                "FALHOU" => $"📞 Ligação recebida do cliente · {quem} atendeu, mas a ligação não conectou",
                _ when c.Motivo == "numero_ocupado" => $"📞 Ligação perdida do cliente às {c.Inicio:HH:mm} · o número estava em outra ligação",
                _ => $"📞 Ligação perdida do cliente às {c.Inicio:HH:mm} · tocou para {(c.ParaTodos ? "todos" : c.Responsavel)}"
            };
        }

        return c.Situacao switch
        {
            "ATENDIDA" => $"📞 {quem} ligou para o cliente · duração {dur}",
            "RECUSADA" => $"📞 {quem} ligou para o cliente · o cliente recusou",
            "OCUPADO" => $"📞 {quem} ligou para o cliente · ocupado",
            "CANCELADA" => $"📞 {quem} ligou para o cliente · cancelou antes de atender",
            "FALHOU" => $"📞 {quem} ligou para o cliente · a ligação falhou",
            _ => $"📞 {quem} ligou para o cliente · não atendeu"
        };
    }

    // ============================================================ banco

    protected virtual async Task GarantirTabelaAsync()
    {
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(@"
IF OBJECT_ID('dbo.TicketLigacao', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.TicketLigacao (
        Codigo            bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        CodEmp            int          NOT NULL,
        CodTicketChamadoC int          NULL,
        CodCliente        int          NULL,
        CodInstancia      int          NOT NULL,
        CallId            varchar(80)  NOT NULL,
        Direcao           varchar(10)  NOT NULL,   -- RECEBIDA / REALIZADA
        Telefone          varchar(30)  NULL,
        Usuario           varchar(50)  NULL,        -- quem atendeu ou quem ligou
        Destinatarios     varchar(500) NULL,        -- para quem tocou (TODOS = sem responsável)
        DataHoraInicio    datetime     NOT NULL,
        DataHoraAtendida  datetime     NULL,
        DataHoraFim       datetime     NULL,
        DuracaoSeg        int          NULL,
        Situacao          varchar(20)  NOT NULL,
        Motivo            varchar(60)  NULL
    );
    CREATE INDEX IX_TicketLigacao_Ticket ON dbo.TicketLigacao (CodTicketChamadoC);
    CREATE INDEX IX_TicketLigacao_Data ON dbo.TicketLigacao (CodEmp, DataHoraInicio);
END", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    protected virtual async Task RegistrarInicioAsync(LigacaoChamada c)
    {
        try
        {
            await using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(@"
INSERT INTO dbo.TicketLigacao
    (CodEmp, CodTicketChamadoC, CodCliente, CodInstancia, CallId, Direcao, Telefone, Usuario, Destinatarios, DataHoraInicio, Situacao)
VALUES
    (@e, NULLIF(@t, 0), NULLIF(@cli, 0), @i, @call, @dir, @tel, NULLIF(@u, ''), @dest, @ini, @sit);
SELECT CAST(SCOPE_IDENTITY() AS bigint);", conn);
            cmd.Parameters.AddWithValue("@e", c.CodEmp);
            cmd.Parameters.AddWithValue("@t", c.CodTicket);
            cmd.Parameters.AddWithValue("@cli", c.CodCliente);
            cmd.Parameters.AddWithValue("@i", c.CodInstancia);
            cmd.Parameters.Add("@call", SqlDbType.VarChar, 80).Value = Corta(c.CallId, 80);
            cmd.Parameters.Add("@dir", SqlDbType.VarChar, 10).Value = c.Recebida ? "RECEBIDA" : "REALIZADA";
            cmd.Parameters.Add("@tel", SqlDbType.VarChar, 30).Value = Corta(c.Telefone, 30);
            cmd.Parameters.Add("@u", SqlDbType.VarChar, 50).Value = Corta(c.Atendente, 50);
            cmd.Parameters.Add("@dest", SqlDbType.VarChar, 500).Value = Corta(c.ParaTodos ? "TODOS" : string.Join(",", c.Destinatarios), 500);
            cmd.Parameters.Add("@ini", SqlDbType.DateTime).Value = c.Inicio;
            cmd.Parameters.Add("@sit", SqlDbType.VarChar, 20).Value = c.Recebida ? "TOCANDO" : "CHAMANDO";
            c.CodRegistro = (long)(await cmd.ExecuteScalarAsync() ?? 0L);
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[LIGACAO] Erro ao registrar a ligação {c.CallId}: {ex.Message}");
        }
    }

    protected virtual async Task AtualizarRegistroAsync(LigacaoChamada c, string situacao)
    {
        try { await c.Preparacao; } catch { }
        if (c.CodRegistro <= 0) return;
        try
        {
            await using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(@"
UPDATE dbo.TicketLigacao
SET Usuario = NULLIF(@u, ''),
    DataHoraAtendida = COALESCE(@at, DataHoraAtendida),
    DataHoraFim = @fim,
    DuracaoSeg = @dur,
    Situacao = @sit,
    Motivo = NULLIF(@mot, '')
WHERE Codigo = @cod;", conn);
            cmd.Parameters.Add("@u", SqlDbType.VarChar, 50).Value = Corta(c.Atendente, 50);
            cmd.Parameters.Add("@at", SqlDbType.DateTime).Value = (object?)c.ConectadaEm ?? DBNull.Value;
            cmd.Parameters.Add("@fim", SqlDbType.DateTime).Value = (object?)c.Fim ?? DBNull.Value;
            cmd.Parameters.Add("@dur", SqlDbType.Int).Value = c.Fim is null ? DBNull.Value : c.SegundosConectada;
            cmd.Parameters.Add("@sit", SqlDbType.VarChar, 20).Value = Corta(situacao, 20);
            cmd.Parameters.Add("@mot", SqlDbType.VarChar, 60).Value = Corta(c.Motivo, 60);
            cmd.Parameters.AddWithValue("@cod", c.CodRegistro);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[LIGACAO] Erro ao atualizar a ligação {c.CallId}: {ex.Message}");
        }
    }

    /// <summary>Nota interna no histórico do ticket (mesmo formato da finalização automática: não vai para o WhatsApp).</summary>
    protected virtual async Task InserirNotaNoTicketAsync(LigacaoChamada c)
    {
        if (c.CodTicket <= 0 && c.CodCard > 0)
        {
            await InserirNotaNoCardAsync(c);
            return;
        }
        if (c.CodTicket <= 0) return;
        await InserirNotaAsync(c.CodEmp, c.CodTicket, TextoNota(c), string.IsNullOrEmpty(c.Atendente) ? "HELP" : c.Atendente);
    }

    /// <summary>Nota interna no histórico do card (não vai para o WhatsApp).</summary>
    protected virtual async Task InserirNotaNoCardAsync(LigacaoChamada c)
    {
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(@"
INSERT INTO CRMAnotacao
    (CodCRMC, DataHora, Anotacao, Usuario, EnvioCliente, StatusWhatsApp, WhatsAppEnviado, LidoSuporte, Alterado, MensagemExcluida, CodEmp)
VALUES
    (@k, GETDATE(), @nota, @u, 'N', 'interno', 'S', 'S', 'N', 'N', @e);", conn);
        cmd.Parameters.AddWithValue("@k", c.CodCard);
        cmd.Parameters.AddWithValue("@e", c.CodEmp);
        cmd.Parameters.Add("@nota", SqlDbType.NVarChar, -1).Value = TextoNota(c);
        cmd.Parameters.Add("@u", SqlDbType.VarChar, 50).Value = Corta(string.IsNullOrEmpty(c.Atendente) ? "HELP" : c.Atendente, 50);
        await cmd.ExecuteNonQueryAsync();
    }

    protected virtual async Task InserirNotaAsync(int codEmp, int codTicket, string texto, string usuario)
    {
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(@"
INSERT INTO TicketChamadoD
    (CodEmp, CodTicketChamadoC, Anotacao, DataHora, Usuario,
     TelefoneWhatsApp, CodInstancia, LidoSuporte, EnvioCliente, LidoCliente, StatusWhatsApp, Interno)
VALUES
    (@e, @t, @nota, GETDATE(), @u, NULL, NULL, 'S', 'N', NULL, 'interno', 'S');", conn);
        cmd.Parameters.AddWithValue("@e", codEmp);
        cmd.Parameters.AddWithValue("@t", codTicket);
        cmd.Parameters.Add("@nota", SqlDbType.NVarChar, -1).Value = texto;
        cmd.Parameters.Add("@u", SqlDbType.VarChar, 50).Value = Corta(usuario, 50);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task RegistrarOcupadoAsync(int inst, string telefone)
    {
        // Cliente ligou enquanto o número já estava em outra ligação: fica como perdida
        var c = new LigacaoChamada
        {
            CallId = "ocupado-" + Guid.NewGuid().ToString("N")[..12],
            CodInstancia = inst,
            Recebida = true,
            Telefone = SoDigitos(telefone),
            Estado = "tocando",
            ParaTodos = true
        };
        try
        {
            c.CodEmp = await EmpresaDaInstanciaAsync(inst);
            var t = c.Telefone.Length >= 10 ? await BuscarTicketAbertoAsync(c.Telefone, c.CodEmp) : null;
            if (t is not null)
            {
                c.CodTicket = t.Value.Codigo;
                c.CodCliente = t.Value.CodCliente;
                c.NomeCliente = t.Value.NomeCliente;
                c.Responsavel = t.Value.Responsavel;
            }
            await RegistrarInicioAsync(c);
            c.Fim = DateTime.Now;
            c.Motivo = "numero_ocupado";
            c.Situacao = "PERDIDA";
            c.Estado = "encerrada";
            await AtualizarRegistroAsync(c, "PERDIDA");
            await InserirNotaNoTicketAsync(c);
            Notificar("encerrada", c);
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[LIGACAO] Erro ao registrar ligação perdida (ocupado): {ex.Message}");
        }
    }

    protected virtual async Task<int> EmpresaDaInstanciaAsync(int inst)
    {
        if (_empresaDaInstancia.TryGetValue(inst, out var e)) return e;
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand("SELECT CodEmp FROM WhatsAppInstancia WHERE Codigo = @c", conn);
        cmd.Parameters.AddWithValue("@c", inst);
        var v = await cmd.ExecuteScalarAsync();
        var emp = v is null or DBNull ? 2 : Convert.ToInt32(v);
        _empresaDaInstancia[inst] = emp;
        return emp;
    }

    /// <summary>Nome da conexão de WhatsApp (WhatsAppInstancia.Nome), mostrado no cartão da ligação como o setor.</summary>
    protected virtual async Task<string> NomeDaInstanciaAsync(int inst)
    {
        try
        {
            await using var conn = new SqlConnection(_conn);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand("SELECT Nome FROM WhatsAppInstancia WITH (NOLOCK) WHERE Codigo = @c", conn);
            cmd.Parameters.AddWithValue("@c", inst);
            var v = await cmd.ExecuteScalarAsync();
            var nome = v is null or DBNull ? "" : Convert.ToString(v)!.Trim();
            if (nome.Length > 0) return nome;
        }
        catch (Exception ex)
        {
            LogHelper.Log($"[LIGACAO] Não deu para ler o nome da conexão {inst}: {ex.Message}");
        }
        return Sessao(inst)?.Nome?.Trim() ?? "";
    }

    private const string LimpaTel =
        "REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL({0},''),'(',''),')',''),'-',''),' ',''),'+',''),'.','')";

    protected virtual async Task<(int Codigo, int CodCliente, string NomeCliente, string Responsavel)?> BuscarTicketAbertoAsync(string telefone, int codEmp)
    {
        var variantes = TelefoneBR.GerarVariantes(telefone);
        if (variantes.Count == 0) variantes = new() { telefone };
        var nomes = variantes.Select((_, i) => "@v" + i).ToList();

        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand($@"
SELECT TOP 1 T.Codigo, ISNULL(T.CodCliente, 0) AS CodCliente, ISNULL(T.Usuario, '') AS Usuario,
       COALESCE(NULLIF(LTRIM(RTRIM(C.Apelido)), ''), C.Nome, '') AS NomeCliente
FROM TicketChamadoC T WITH (NOLOCK)
LEFT JOIN Cliente C WITH (NOLOCK) ON C.Codigo = T.CodCliente AND C.CodEmp = T.CodEmp
WHERE T.CodEmp = @e
  AND ISNULL(T.CodSituacao, 1) <> 3
  AND {string.Format(LimpaTel, "T.TelefoneWhatsApp")} IN ({string.Join(",", nomes)})
ORDER BY T.Codigo DESC", conn);
        cmd.Parameters.AddWithValue("@e", codEmp);
        for (var i = 0; i < variantes.Count; i++) cmd.Parameters.AddWithValue(nomes[i], variantes[i]);

        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        var resp = (r["Usuario"]?.ToString() ?? "").Trim();
        if (resp.Equals("NOVO", StringComparison.OrdinalIgnoreCase)) resp = "";
        return (Convert.ToInt32(r["Codigo"]), Convert.ToInt32(r["CodCliente"]), r["NomeCliente"]?.ToString() ?? "", Norm(resp));
    }

    /// <summary>
    /// Ligação de quem não tem ticket aberto: mesma regra da mensagem recebida (WhatsGwController.ObterOuCriarTicketAsync).
    /// Reaproveita o finalizado há menos de 24h (volta para NOVO) ou abre um novo: Usuario NOVO, Novo S,
    /// cliente pelo histórico do número e depois pelo cadastro, contato = último usado neste número.
    /// Número de Comercial/Vendas não abre ticket (lá a mensagem vira card do CRM).
    /// </summary>
    protected virtual async Task<(int Codigo, int CodCliente, string NomeCliente, bool Reaberto)?> AbrirTicketDaLigacaoAsync(string telefone, int inst, int codEmp)
    {
        var tel = SoDigitos(telefone);
        if (tel.Length < 10) return null;
        var variantes = TelefoneBR.GerarVariantes(tel);
        if (variantes.Count == 0) variantes = new() { tel };
        var lista = string.Join(",", variantes.Select((_, i) => "@v" + i));
        var telTicket = string.Format(LimpaTel, "T.TelefoneWhatsApp");

        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();

        if (inst > 0)
        {
            await using var cmdCom = new SqlCommand(@"
SELECT COUNT(1) FROM WhatsAppInstancia WITH (NOLOCK)
WHERE Codigo = @i AND (UPPER(Nome) LIKE '%COMERCIAL%' OR UPPER(Nome) LIKE '%CRMC%' OR UPPER(Nome) LIKE '%VENDA%')", conn);
            cmdCom.Parameters.AddWithValue("@i", inst);
            if (Convert.ToInt32(await cmdCom.ExecuteScalarAsync()) > 0) return null;
        }

        await using var cmd = new SqlCommand($@"
SET XACT_ABORT ON;
BEGIN TRAN;

DECLARE @Cod int = NULL, @Sit int = NULL;
SELECT TOP 1 @Cod = T.Codigo, @Sit = ISNULL(T.CodSituacao, 1)
FROM TicketChamadoC T WITH (UPDLOCK, ROWLOCK)
WHERE T.CodEmp = @e
  AND {telTicket} IN ({lista})
  AND (ISNULL(T.CodSituacao, 1) <> 3 OR T.DataHoraUltimaGravacao >= DATEADD(HOUR, -24, GETDATE()))
ORDER BY T.Codigo DESC;

IF @Cod IS NOT NULL
BEGIN
    IF @Sit = 3
        UPDATE TicketChamadoC
        SET CodSituacao = 1, Usuario = 'NOVO', Novo = 'S',
            CodInstanciaWhatsApp = CASE WHEN @inst > 0 THEN @inst ELSE CodInstanciaWhatsApp END
        WHERE Codigo = @Cod AND CodEmp = @e;
    ELSE
        UPDATE TicketChamadoC SET CodInstanciaWhatsApp = @inst
        WHERE Codigo = @Cod AND CodEmp = @e AND CodInstanciaWhatsApp IS NULL AND @inst > 0;
END
ELSE
BEGIN
    DECLARE @Cli int = NULL, @Nome varchar(200) = '', @Contato varchar(100) = '';

    SELECT TOP 1 @Cli = T.CodCliente, @Nome = ISNULL(C.Nome, '')
    FROM TicketChamadoC T
    LEFT JOIN Cliente C ON C.Codigo = T.CodCliente AND C.CodEmp = T.CodEmp
    WHERE T.CodEmp = @e AND ISNULL(T.CodCliente, 0) > 0
      AND {telTicket} IN ({lista})
      AND C.Codigo IS NOT NULL AND ISNULL(C.Nome, '') LIKE '%[^0-9 ()+.-]%'
    ORDER BY T.Codigo DESC;

    IF @Cli IS NULL
        SELECT TOP 1 @Cli = Codigo, @Nome = ISNULL(Nome, '')
        FROM Cliente
        WHERE CodEmp = @e AND ISNULL(Nome, '') LIKE '%[^0-9 ()+.-]%'
          AND ({string.Format(LimpaTel, "Celular")} IN ({lista}) OR {string.Format(LimpaTel, "Telefone")} IN ({lista}))
        ORDER BY Codigo DESC;

    SELECT TOP 1 @Contato = LTRIM(RTRIM(T.UsuarioAbertura))
    FROM TicketChamadoC T
    WHERE T.CodEmp = @e AND {telTicket} IN ({lista}) AND LTRIM(RTRIM(ISNULL(T.UsuarioAbertura, ''))) <> ''
    ORDER BY T.Codigo DESC;

    DECLARE @Novo TABLE (Codigo int);
    INSERT INTO TicketChamadoC
        (CodEmp, Status, CodSituacao, CodSetor, DataAbertura, DataHoraAbertura, Usuario,
         CodCliente, Assunto, UsuarioAbertura, TelefoneWhatsApp, ChatTipo, Novo, CodInstanciaWhatsApp)
    OUTPUT INSERTED.Codigo INTO @Novo
    VALUES
        (@e, 1, 1, 1, CAST(GETDATE() AS date), GETDATE(), 'NOVO',
         @Cli,
         LEFT(CASE WHEN LTRIM(RTRIM(@Nome)) <> '' THEN LTRIM(RTRIM(@Nome)) ELSE 'Ligação de WhatsApp' END, 150),
         LEFT(CASE WHEN @Contato <> '' THEN @Contato ELSE LTRIM(RTRIM(@Nome)) END, 50),
         @tel, 'user', 'S', CASE WHEN @inst > 0 THEN @inst END);
    SELECT @Cod = Codigo FROM @Novo;
END

COMMIT;

SELECT T.Codigo, ISNULL(T.CodCliente, 0) AS CodCliente,
       COALESCE(NULLIF(LTRIM(RTRIM(C.Apelido)), ''), C.Nome, '') AS NomeCliente,
       CAST(CASE WHEN @Sit = 3 THEN 1 ELSE 0 END AS bit) AS Reaberto
FROM TicketChamadoC T WITH (NOLOCK)
LEFT JOIN Cliente C WITH (NOLOCK) ON C.Codigo = T.CodCliente AND C.CodEmp = T.CodEmp
WHERE T.Codigo = @Cod AND T.CodEmp = @e;", conn);
        cmd.CommandTimeout = 15;
        cmd.Parameters.AddWithValue("@e", codEmp);
        cmd.Parameters.AddWithValue("@inst", inst);
        cmd.Parameters.Add("@tel", SqlDbType.VarChar, 30).Value = Corta(tel, 30);
        for (var i = 0; i < variantes.Count; i++) cmd.Parameters.AddWithValue("@v" + i, variantes[i]);

        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        return (Convert.ToInt32(r["Codigo"]), Convert.ToInt32(r["CodCliente"]), r["NomeCliente"]?.ToString() ?? "", (bool)r["Reaberto"]);
    }

    protected virtual async Task<(int Codigo, string Nome)?> BuscarClientePorTelefoneAsync(string telefone, int codEmp)
    {
        var variantes = TelefoneBR.GerarVariantes(telefone);
        if (variantes.Count == 0) return null;
        var nomes = variantes.Select((_, i) => "@v" + i).ToList();
        var lista = string.Join(",", nomes);

        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand($@"
SELECT TOP 1 C.Codigo, COALESCE(NULLIF(LTRIM(RTRIM(C.Apelido)), ''), C.Nome, '') AS Nome
FROM Cliente C WITH (NOLOCK)
WHERE C.CodEmp = @e
  AND ({string.Format(LimpaTel, "C.Celular")} IN ({lista}) OR {string.Format(LimpaTel, "C.Telefone")} IN ({lista})
       OR '55' + {string.Format(LimpaTel, "C.Celular")} IN ({lista}) OR '55' + {string.Format(LimpaTel, "C.Telefone")} IN ({lista}))
ORDER BY C.Codigo DESC", conn);
        cmd.Parameters.AddWithValue("@e", codEmp);
        for (var i = 0; i < variantes.Count; i++) cmd.Parameters.AddWithValue(nomes[i], variantes[i]);
        try
        {
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return null;
            return (Convert.ToInt32(r["Codigo"]), r["Nome"]?.ToString() ?? "");
        }
        catch
        {
            return null; // cadastro sem essas colunas: segue só com o telefone
        }
    }

    /// <summary>Telefone e conexão do card: a gravada no card, a da última mensagem do card ou a única conexão Comercial conectada.</summary>
    protected virtual async Task<(string Telefone, int? CodInstancia, int CodCliente, string NomeCliente, string Responsavel)?> CarregarCardAsync(int codCard, int codEmp)
    {
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(@"
SELECT COALESCE(NULLIF(LTRIM(RTRIM(K.TelefoneWhatsApp)), ''), NULLIF(LTRIM(RTRIM(K.Celular)), ''), '') AS Telefone,
       COALESCE(
           NULLIF(K.CodInstanciaWhatsApp, 0),
           (SELECT TOP 1 A.CodInstancia FROM CRMAnotacao A WITH (NOLOCK)
             WHERE A.CodCRMC = K.Codigo AND A.CodEmp = K.CodEmp AND A.CodInstancia IS NOT NULL
             ORDER BY A.Codigo DESC),
           (SELECT CASE WHEN COUNT(1) = 1 THEN MIN(I.Codigo) END FROM WhatsAppInstancia I WITH (NOLOCK)
             WHERE UPPER(I.Nome) LIKE '%COMERCIAL%' AND I.Status = 'conectado' AND I.CodEmp = K.CodEmp)
       ) AS CodInstancia,
       ISNULL(K.CodCliente, 0) AS CodCliente, ISNULL(K.UsuarioCard, '') AS Usuario,
       COALESCE(NULLIF(LTRIM(RTRIM(K.NomeCliente)), ''), NULLIF(LTRIM(RTRIM(K.Descricao)), ''), '') AS NomeCliente
FROM CRMC K WITH (NOLOCK)
WHERE K.Codigo = @k AND K.CodEmp = @e", conn);
        cmd.Parameters.AddWithValue("@k", codCard);
        cmd.Parameters.AddWithValue("@e", codEmp);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        int? inst = r["CodInstancia"] is DBNull ? null : Convert.ToInt32(r["CodInstancia"]);
        return (r["Telefone"]?.ToString() ?? "", inst, Convert.ToInt32(r["CodCliente"]), r["NomeCliente"]?.ToString() ?? "", Norm((r["Usuario"]?.ToString() ?? "").Trim()));
    }

    protected virtual async Task<(string Telefone, int? CodInstancia, int CodCliente, string NomeCliente, string Responsavel)?> CarregarTicketAsync(int codTicket, int codEmp)
    {
        await using var conn = new SqlConnection(_conn);
        await conn.OpenAsync();
        await using var cmd = new SqlCommand(@"
SELECT T.TelefoneWhatsApp,
       COALESCE(
           T.CodInstanciaWhatsApp,
           (SELECT TOP 1 D.CodInstancia FROM TicketChamadoD D WITH (NOLOCK)
             WHERE D.CodTicketChamadoC = T.Codigo AND D.CodInstancia IS NOT NULL
             ORDER BY CASE WHEN D.EnvioCliente = 'S' THEN 0 ELSE 1 END, D.Codigo DESC),
           (SELECT CASE WHEN COUNT(1) = 1 THEN MIN(I.Codigo) END FROM WhatsAppInstancia I WITH (NOLOCK)
             WHERE UPPER(I.Nome) LIKE '%SUPORTE%' AND I.Status = 'conectado' AND I.CodEmp = T.CodEmp)
       ) AS CodInstanciaWhatsApp,
       ISNULL(T.CodCliente, 0) AS CodCliente, ISNULL(T.Usuario, '') AS Usuario,
       COALESCE(NULLIF(LTRIM(RTRIM(C.Apelido)), ''), C.Nome, '') AS NomeCliente
FROM TicketChamadoC T WITH (NOLOCK)
LEFT JOIN Cliente C WITH (NOLOCK) ON C.Codigo = T.CodCliente AND C.CodEmp = T.CodEmp
WHERE T.Codigo = @t AND T.CodEmp = @e", conn);
        cmd.Parameters.AddWithValue("@t", codTicket);
        cmd.Parameters.AddWithValue("@e", codEmp);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;
        int? inst = r["CodInstanciaWhatsApp"] is DBNull ? null : Convert.ToInt32(r["CodInstanciaWhatsApp"]);
        var resp = (r["Usuario"]?.ToString() ?? "").Trim();
        if (resp.Equals("NOVO", StringComparison.OrdinalIgnoreCase)) resp = "";
        return (r["TelefoneWhatsApp"]?.ToString() ?? "", inst, Convert.ToInt32(r["CodCliente"]), r["NomeCliente"]?.ToString() ?? "", Norm(resp));
    }

    // ============================================================ utilitários

    private void Notificar(string tipo, LigacaoChamada? c = null)
    {
        var handlers = OnEvento;
        if (handlers is null) return;
        var ev = new LigacaoEvento(tipo, c);
        foreach (Action<LigacaoEvento> h in handlers.GetInvocationList())
        {
            try { h(ev); }
            catch { /* uma tela com problema não pode impedir as outras */ }
        }
    }

    private static string Norm(string? usuario) => (usuario ?? "").Trim().ToUpperInvariant();
    private static string SoDigitos(string? v) => new((v ?? "").Where(char.IsDigit).ToArray());
    private static string Corta(string? v, int max) => (v ?? "").Length <= max ? v ?? "" : v![..max];

    private static string Str(JsonElement e, string nome) =>
        e.TryGetProperty(nome, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static int Int(JsonElement e, string nome) =>
        e.TryGetProperty(nome, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;
}
