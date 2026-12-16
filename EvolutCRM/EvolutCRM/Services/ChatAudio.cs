namespace EvolutCRM.Services;

/// <summary>Áudio gravado no Chat Interno (wwwroot/js/chat-audio.js).</summary>
public sealed class ChatAudioGravado
{
    public string? Base64 { get; set; }
    public string? Mime { get; set; }
    public long Ms { get; set; }
}

/// <summary>
/// Regras do áudio do Chat Interno. O áudio vai como mensagem "FILE" com ArquivoMime audio/*:
/// quem ainda não tem o player (versão antiga do app) vê um arquivo para baixar.
/// </summary>
/// <summary>Vídeo do Chat Interno: gravação de tela (wwwroot/js/screen-recorder.js, a mesma do ticket) ou arquivo de vídeo.</summary>
public static class ChatVideo
{
    public static bool EhVideo(string? mime, string? nome) =>
        !ChatAudio.EhAudio(mime, nome) &&
        ((mime ?? "").StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
         new[] { ".mp4", ".webm", ".mov", ".m4v" }.Any(e => (nome ?? "").EndsWith(e, StringComparison.OrdinalIgnoreCase)));
}

/// <summary>Resultado de evolutScreenRecorder.parar (igual ao ticket).</summary>
public sealed class GravacaoTela
{
    public string FileName { get; set; } = "";
    public string MimeType { get; set; } = "";
    public string Base64 { get; set; } = "";
}

public static class ChatAudio
{
    /// <summary>Gravação para sozinha (e envia) ao chegar nesse tempo.</summary>
    public const int MaxSegundos = 300;

    public static string Extensao(string? mime) => (mime ?? "").ToLowerInvariant() switch
    {
        var m when m.Contains("ogg") => ".ogg",
        var m when m.Contains("mp4") || m.Contains("aac") => ".m4a",
        var m when m.Contains("mpeg") => ".mp3",
        _ => ".webm"
    };

    public static string Duracao(int segundos) => $"{segundos / 60}:{segundos % 60:00}";

    public static string NomeArquivo(long ms, string? mime) =>
        $"Áudio {Duracao((int)Math.Max(1, Math.Round(ms / 1000d)))}{Extensao(mime)}";

    public static bool EhAudio(string? mime, string? nome) =>
        (mime ?? "").StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ||
        (nome ?? "").StartsWith("Áudio ", StringComparison.Ordinal) &&
        new[] { ".webm", ".ogg", ".m4a", ".mp3", ".opus", ".wav" }.Any(e => (nome ?? "").EndsWith(e, StringComparison.OrdinalIgnoreCase));
}
