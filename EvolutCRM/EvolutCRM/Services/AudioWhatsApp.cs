namespace EvolutCRM.Services;

/// <summary>
/// Regra do áudio que vai para o WhatsApp como mensagem de voz: tem que ser OGG/Opus de verdade.
/// Áudio gravado em WebM (ou MP4) e marcado como OGG não abre no iPhone e, nas versões novas, nem no Android.
/// </summary>
public static class AudioWhatsApp
{
    public const string MimeType = "audio/ogg; codecs=opus";

    public const string MensagemFormatoInvalido =
        "O áudio não foi gravado no formato do WhatsApp. Atualize a página (Ctrl+F5) e grave de novo.";

    /// <summary>Cabeçalho "OggS" + "OpusHead" no primeiro pacote.</summary>
    public static bool EhOggOpus(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < 36) return false;
        if (bytes[0] != 0x4F || bytes[1] != 0x67 || bytes[2] != 0x67 || bytes[3] != 0x53) return false;   // OggS
        var inicio = System.Text.Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 120));
        return inicio.Contains("OpusHead", StringComparison.Ordinal);
    }
}
