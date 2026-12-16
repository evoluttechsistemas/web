using System.Collections.Concurrent;

namespace EvolutCRM.Models;

/// <summary>Uma ligação de WhatsApp em andamento (recebida ou feita pelo HELP). Vive em memória no LigacaoService.</summary>
public sealed class LigacaoChamada
{
    public string CallId { get; init; } = "";
    public int CodInstancia { get; init; }
    public int CodEmp { get; set; }
    /// <summary>true = o cliente ligou; false = o atendente ligou pelo HELP.</summary>
    public bool Recebida { get; init; }
    public string Telefone { get; set; } = "";
    public string Jid { get; set; } = "";
    public int CodTicket { get; set; }
    /// <summary>Card do CRM (comercial) quando a ligação foi feita pelo botão Ligar do card.</summary>
    public int CodCard { get; set; }
    public int CodCliente { get; set; }
    public string NomeCliente { get; set; } = "";
    /// <summary>Nome da conexão de WhatsApp que recebeu/fez a ligação (ex.: Comercial, Suporte).</summary>
    public string Setor { get; set; } = "";
    /// <summary>Responsável do ticket quando a ligação chegou (vazio = sem responsável).</summary>
    public string Responsavel { get; set; } = "";
    /// <summary>true = ninguém responsável disponível: toca para todos da empresa.</summary>
    public bool ParaTodos { get; set; }
    public List<string> Destinatarios { get; set; } = new();
    /// <summary>Quem dispensou a chamada no próprio HELP (quando toca para todos).</summary>
    public ConcurrentDictionary<string, byte> Ignoraram { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Quem atendeu (recebida) ou quem ligou (feita).</summary>
    public string Atendente { get; set; } = "";
    /// <summary>tocando, chamando, conectando, ativa, celular, encerrada</summary>
    public string Estado { get; set; } = "tocando";
    public DateTime Inicio { get; init; } = DateTime.Now;
    public DateTime? ConectadaEm { get; set; }
    public DateTime? Fim { get; set; }
    public bool Mutado { get; set; }
    public string Motivo { get; set; } = "";
    public string Situacao { get; set; } = "";
    public string RecusadaPor { get; set; } = "";
    public long CodRegistro { get; set; }

    /// <summary>Concluída quando o HELP já achou o ticket e o responsável (só então aparece na tela).</summary>
    public Task Preparacao { get; set; } = Task.CompletedTask;
    public bool Pronta { get; set; }

    public bool Encerrada => Estado == "encerrada";
    public bool EmCurso => !Encerrada && Estado != "celular";

    public string NomeExibicao =>
        !string.IsNullOrWhiteSpace(NomeCliente) ? NomeCliente : LigacaoFormato.Telefone(Telefone);

    public int SegundosConectada =>
        ConectadaEm is null ? 0 : (int)Math.Max(0, ((Fim ?? DateTime.Now) - ConectadaEm.Value).TotalSeconds);
}

/// <summary>Número de WhatsApp com ligação ativada no serviço HelpLigacao.</summary>
public sealed class LigacaoSessao
{
    public int Instancia { get; set; }
    public string Nome { get; set; } = "";
    /// <summary>iniciando, qr, conectado, desconectado, erro</summary>
    public string Status { get; set; } = "";
    public string Numero { get; set; } = "";
    public string? Qr { get; set; }
    public string Erro { get; set; } = "";
    public bool EmLigacao { get; set; }
}

/// <summary>Aviso para as telas: recebida, atualizada, atendida, encerrada, sessoes, servico.</summary>
public sealed record LigacaoEvento(string Tipo, LigacaoChamada? Chamada = null);

/// <summary>Passe de uso único para o navegador abrir o áudio de uma ligação (emitido pelo Blazor, que sabe quem é o usuário).</summary>
public sealed record LigacaoPasseAudio(string CallId, int CodInstancia, string Usuario, DateTime ExpiraEm);

public static class LigacaoFormato
{
    public static string Telefone(string? numero)
    {
        var d = new string((numero ?? "").Where(char.IsDigit).ToArray());
        if (d.StartsWith("55") && d.Length >= 12) d = d[2..];
        return d.Length switch
        {
            11 => $"({d[..2]}) {d[2..7]}-{d[7..]}",
            10 => $"({d[..2]}) {d[2..6]}-{d[6..]}",
            _ => string.IsNullOrEmpty(d) ? "número oculto" : d
        };
    }

    public static string Duracao(int segundos)
    {
        if (segundos <= 0) return "0s";
        var t = TimeSpan.FromSeconds(segundos);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:00}min" : t.Minutes > 0 ? $"{t.Minutes}min{t.Seconds:00}s" : $"{t.Seconds}s";
    }

    public static string Relogio(int segundos)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, segundos));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }
}
