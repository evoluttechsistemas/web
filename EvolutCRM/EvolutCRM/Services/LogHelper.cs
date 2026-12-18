namespace EvolutCRM.Services;

public static class LogHelper
{
    private static readonly string Pasta = @"C:\FTP\Site\Help\logs";
    // Várias telas gravam ao mesmo tempo: sem a trava, uma escrita esbarra na outra
    // ("arquivo em uso") e a linha de log se perde
    private static readonly object _trava = new();

    public static void Log(string texto)
    {
        try
        {
            if (!Directory.Exists(Pasta))
                Directory.CreateDirectory(Pasta);

            var arquivo = Path.Combine(Pasta, $"ia-{DateTime.Now:yyyy-MM-dd}.log");

            var linha = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {texto}{Environment.NewLine}";
            lock (_trava)
                File.AppendAllText(arquivo, linha);
        }
        catch
        {
            // nunca deixar erro de log quebrar a aplicação
        }
    }
}