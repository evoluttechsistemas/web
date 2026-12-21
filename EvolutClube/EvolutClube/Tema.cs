using System.Text.RegularExpressions;

internal static class Tema
{
    internal static string? Cor(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        var valor=texto.Trim();
        var rgb=Regex.Split(valor,@"[;,\s]+");
        if (rgb.Length==3 && byte.TryParse(rgb[0],out var r)
            && byte.TryParse(rgb[1],out var g) && byte.TryParse(rgb[2],out var b))
            return $"#{r:X2}{g:X2}{b:X2}";
        return Regex.IsMatch(valor,@"\A#?(?:[a-fA-F0-9]{2})?[a-fA-F0-9]{6}\z")
            ? "#"+valor[^6..].ToUpperInvariant() : null;
    }
}
