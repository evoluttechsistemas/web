using System.Collections.Concurrent;
using System.Text;

namespace EvolutCRM.Services;

/// <summary>
/// "Onda" do player de áudio do ticket e do card (só visual).
/// Antes eram 88 elementos por áudio (44 barrinhas desenhadas 2 vezes), refeitos pelo servidor a cada
/// redesenho da tela. Agora as barrinhas viram uma imagem (máscara SVG) num único estilo: 2 elementos por áudio.
/// O desenho é o mesmo de antes: 44 barras de 3 px com 2 px de espaço, alturas fixas por mensagem.
/// </summary>
public static class OndaAudio
{
    private static readonly ConcurrentDictionary<long, string> _cache = new();

    /// <summary>Valor do atributo style da div .tv2-onda (define a variável --tv2-onda usada pelo CSS).</summary>
    public static string Estilo(long semente)
    {
        if (_cache.TryGetValue(semente, out var pronto)) return pronto;
        if (_cache.Count > 5000) _cache.Clear();

        var alturas = Alturas(semente);
        var sb = new StringBuilder("--tv2-onda:url(\"data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' width='218' height='26'%3E", 3200);
        for (var i = 0; i < alturas.Length; i++)
        {
            var a = alturas[i];
            sb.Append("%3Crect x='").Append(i * 5)
              .Append("' y='").Append((26 - a) / 2).Append((26 - a) % 2 == 1 ? ".5" : "")
              .Append("' width='3' height='").Append(a)
              .Append("' rx='1.5'/%3E");
        }
        sb.Append("%3C/svg%3E\")");
        var estilo = sb.ToString();
        _cache[semente] = estilo;
        return estilo;
    }

    // Mesmas alturas de antes (6 a 26 px), fixas por mensagem
    private static int[] Alturas(long semente)
    {
        var r = new int[44];
        for (var i = 0; i < r.Length; i++)
        {
            var v = Math.Abs(Math.Sin(i * 0.9 + semente % 97) * 14 + Math.Sin(i * 0.37 + (semente % 89) * 2) * 6);
            r[i] = Math.Clamp(6 + (int)Math.Round(v), 6, 26);
        }
        return r;
    }
}
