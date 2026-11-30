namespace EvolutCRM.Services;

/// <summary>
/// Imagens, vídeos e áudios dos tickets (TicketChamadoD) e dos cards (CRMAnotacao) guardados em pasta,
/// fora do banco. O banco guarda só o caminho relativo (colunas ArquivoImagem / ArquivoVideo / ArquivoAudio)
/// e a coluna de bytes fica com 0x (vazio): assim todo "Imagem IS NOT NULL" do sistema continua
/// funcionando igual, e quem precisa dos bytes chama <see cref="ResolverAsync"/>.
///
/// Pasta: appsettings "Midias:PastaFisica" (padrão C:\HelpMidias). Não fica dentro de /uploads:
/// os arquivos são de clientes e só saem pelos links assinados (/api/tickets/... e /api/cards/...).
/// </summary>
public static class MidiaArquivo
{
    private static string _pasta = @"C:\HelpMidias";

    /// <summary>True só no servidor de produção (o PC de desenvolvimento usa o mesmo banco).</summary>
    public static bool GravaEmArquivo { get; private set; }

    public static string Pasta => _pasta;

    public static void Configurar(string? pasta, bool gravaEmArquivo)
    {
        if (!string.IsNullOrWhiteSpace(pasta)) _pasta = pasta.Trim();
        GravaEmArquivo = gravaEmArquivo;
    }

    /// <summary>Caminho físico de um caminho relativo gravado no banco (null se inválido).</summary>
    public static string? CaminhoFisico(string? relativo)
    {
        if (string.IsNullOrWhiteSpace(relativo)) return null;
        var rel = relativo.Replace('\\', '/').Trim('/');
        if (rel.Contains("..") || rel.Contains(':')) return null;

        var raiz = Path.GetFullPath(_pasta);
        var completo = Path.GetFullPath(Path.Combine(raiz, rel.Replace('/', Path.DirectorySeparatorChar)));
        return completo.StartsWith(raiz, StringComparison.OrdinalIgnoreCase) ? completo : null;
    }

    /// <summary>Bytes da mídia: os do banco, se ainda estiverem lá; senão lê o arquivo.</summary>
    public static async Task<byte[]?> ResolverAsync(object? bytesBanco, object? arquivo, CancellationToken ct = default)
    {
        if (bytesBanco is byte[] b && b.Length > 0) return b;
        var fis = CaminhoFisico(arquivo as string);
        if (fis == null || !File.Exists(fis)) return null;
        return await File.ReadAllBytesAsync(fis, ct);
    }

    /// <summary>Grava os bytes em {Pasta}/{relativo} (temporário + renomear) e devolve o relativo.</summary>
    public static async Task<string> SalvarAsync(byte[] dados, string relativo, CancellationToken ct = default)
    {
        var fis = CaminhoFisico(relativo) ?? throw new InvalidOperationException("Caminho inválido: " + relativo);
        Directory.CreateDirectory(Path.GetDirectoryName(fis)!);

        var temp = fis + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllBytesAsync(temp, dados, ct);
        File.Move(temp, fis, overwrite: true);

        // confere: só libera o banco se o arquivo ficou inteiro no disco
        if (new FileInfo(fis).Length != dados.Length)
            throw new IOException("Arquivo gravado com tamanho diferente: " + relativo);

        return relativo.Replace('\\', '/');
    }

    /// <summary>Extensão segura a partir do nome do arquivo (ou do mime), com padrão.</summary>
    public static string Extensao(string? nome, string? mime, string padrao)
    {
        var ext = Path.GetExtension(nome ?? "").ToLowerInvariant();
        if (ext.Length is >= 2 and <= 6 && ext.Skip(1).All(char.IsLetterOrDigit)) return ext;

        return (mime ?? "").ToLowerInvariant() switch
        {
            var m when m.StartsWith("image/png") => ".png",
            var m when m.StartsWith("image/jpeg") || m.StartsWith("image/jpg") => ".jpg",
            var m when m.StartsWith("image/gif") => ".gif",
            var m when m.StartsWith("image/webp") => ".webp",
            var m when m.StartsWith("video/mp4") => ".mp4",
            var m when m.StartsWith("video/3gpp") => ".3gp",
            var m when m.StartsWith("video/quicktime") => ".mov",
            var m when m.StartsWith("video/webm") => ".webm",
            var m when m.StartsWith("audio/ogg") || m.StartsWith("audio/opus") => ".ogg",
            var m when m.StartsWith("audio/mpeg") || m.StartsWith("audio/mp3") => ".mp3",
            var m when m.StartsWith("audio/mp4") || m.StartsWith("audio/aac") || m.StartsWith("audio/x-m4a") => ".m4a",
            var m when m.StartsWith("audio/webm") => ".webm",
            var m when m.StartsWith("audio/wav") || m.StartsWith("audio/x-wav") => ".wav",
            _ => padrao
        };
    }
}
