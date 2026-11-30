using EvolutCRM.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Data.SqlClient;
using System.Data;

namespace EvolutCRM.Controllers
{
    /// <summary>
    /// Anexos e áudios dos cards do comercial (CRMAnotacao), servidos por link assinado,
    /// igual aos anexos dos tickets. Assim o card não precisa carregar os bytes em base64.
    /// </summary>
    [ApiController]
    [Route("api/cards")]
    public class CardAnexoController : ControllerBase
    {
        private static readonly FileExtensionContentTypeProvider _tipos = new();
        private readonly IConfiguration _config;

        public CardAnexoController(IConfiguration config)
        {
            _config = config;
        }

        [HttpGet("anexo/{codigo:int}")]
        public async Task<IActionResult> ObterAnexo(int codigo, [FromQuery] string? s, CancellationToken ct)
        {
            // Sem login de API: o link só abre com a assinatura gerada pelo HELP (não dá para trocar o número)
            if (!AssinaturaHelp.Confere("card-anexo", codigo.ToString(), s)) return NotFound();

            await using var conn = new SqlConnection(_config.GetConnectionString("Connection"));
            await conn.OpenAsync(ct);

            const string sql = @"
SELECT TOP 1 Imagem, NomeImagem, ArquivoImagem
FROM CRMAnotacao
WHERE Codigo = @Codigo
  AND Imagem IS NOT NULL;";

            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.Add("@Codigo", SqlDbType.Int).Value = codigo;
            await using var rd = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
            if (!await rd.ReadAsync(ct)) return NotFound();

            var bytes = (byte[])rd["Imagem"];
            var nome = rd["NomeImagem"] as string;
            // Já foi para a pasta (MigracaoMidiasService): no banco fica 0x e o caminho em ArquivoImagem
            var fisico = bytes.Length == 0 ? MidiaArquivo.CaminhoFisico(rd["ArquivoImagem"] as string) : null;
            if (bytes.Length == 0 && (fisico == null || !System.IO.File.Exists(fisico)))
                return NotFound();
            if (string.IsNullOrWhiteSpace(nome)) nome = "imagem.jpg";
            nome = nome.Replace("\"", "");

            if (!_tipos.TryGetContentType(nome, out var tipo)) tipo = "application/octet-stream";

            var ext = Path.GetExtension(nome).ToLowerInvariant();
            var inline = tipo.StartsWith("image/") || tipo.StartsWith("video/") || tipo.StartsWith("audio/")
                         || ext is ".pdf" or ".txt" or ".csv" or ".xml" or ".json";

            Response.Headers["Content-Disposition"] = $"{(inline ? "inline" : "attachment")}; filename=\"{nome}\"";
            // O anexo de uma mensagem nunca muda: o navegador guarda e não baixa de novo
            Response.Headers.CacheControl = "private, max-age=604800";
            if (fisico != null) return PhysicalFile(fisico, tipo, enableRangeProcessing: true);
            return File(bytes, tipo, enableRangeProcessing: true);
        }

        [HttpGet("audio/{codigo:int}")]
        public async Task<IActionResult> ObterAudio(int codigo, [FromQuery] string? s, CancellationToken ct)
        {
            if (!AssinaturaHelp.Confere("card-audio", codigo.ToString(), s)) return NotFound();

            await using var conn = new SqlConnection(_config.GetConnectionString("Connection"));
            await conn.OpenAsync(ct);

            const string sql = @"
SELECT TOP 1 Audio, AudioMimeType, ArquivoAudio
FROM CRMAnotacao
WHERE Codigo = @Codigo
  AND Audio IS NOT NULL;";

            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.Add("@Codigo", SqlDbType.Int).Value = codigo;
            await using var rd = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow, ct);
            if (!await rd.ReadAsync(ct)) return NotFound();

            var bytes = (byte[])rd["Audio"];
            var tipo = rd["AudioMimeType"]?.ToString();
            if (string.IsNullOrWhiteSpace(tipo)) tipo = "audio/ogg";

            // Já foi para a pasta (MigracaoMidiasService): no banco fica 0x e o caminho em ArquivoAudio
            var fisico = bytes.Length == 0 ? MidiaArquivo.CaminhoFisico(rd["ArquivoAudio"] as string) : null;
            if (bytes.Length == 0 && (fisico == null || !System.IO.File.Exists(fisico)))
                return NotFound();

            Response.Headers.CacheControl = "private, max-age=604800";
            if (fisico != null) return PhysicalFile(fisico, tipo, enableRangeProcessing: true);
            return File(bytes, tipo, enableRangeProcessing: true);
        }
    }
}
