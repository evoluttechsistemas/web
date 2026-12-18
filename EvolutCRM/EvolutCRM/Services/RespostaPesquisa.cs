using System.Text.RegularExpressions;

namespace EvolutCRM.Services;

internal static class RespostaPesquisa
{
    internal static (int Nota,string Comentario)? Ler(string? texto, bool binaria)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        var m = Regex.Match(texto.Trim(), @"^(?:nota\s*|⭐\s*)?([1-5])(?:\uFE0F?\u20E3)?(?:\s*(?:[.!]|👍|👎)?|\s*[-–—:,.]\s*(.*)|\s+((?:bom|ruim|ótimo|otimo|excelente|péssimo|pessimo|muito|atendimento)\b.*))$", RegexOptions.IgnoreCase|RegexOptions.Singleline);
        if (!m.Success) return null;
        int nota = m.Groups[1].Value[0]-'0';
        if (binaria && (nota>2 || (nota==1 && texto.Contains("👎")) || (nota==2 && texto.Contains("👍")))) return null;
        var comentario=(m.Groups[2].Value+m.Groups[3].Value).Trim();
        if (comentario.Length>500 || Regex.IsMatch(comentario,@"^(?:\d|minutos?\b|dias?\b|horas?\b)",RegexOptions.IgnoreCase)) return null;
        return (nota,comentario);
    }
}
