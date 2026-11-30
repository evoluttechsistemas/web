using EvolutCRM.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using System.Data;

namespace EvolutCRM.Controllers
{
    [ApiController]
    [Route("api/tickets")]
    public class TicketsMonitorController : ControllerBase
    {
        private readonly TicketService _ticketService;
        private readonly IConfiguration _config;

        public TicketsMonitorController(TicketService ticketService, IConfiguration config)
        {
            _ticketService = ticketService;
            _config = config;
        }

        [Authorize]
        [HttpGet("pendentes")]
        public async Task<IActionResult> GetPendentes()
        {
            var usuario = User.Identity?.Name;

            if (string.IsNullOrWhiteSpace(usuario))
                return Unauthorized();

            var result = await _ticketService.ObterPendentesParaUsuarioAsync(usuario);

            return Ok(result);
        }

        [HttpGet("anexo/{codigo:int}")]
        public async Task<IActionResult> ObterAnexo(int codigo, [FromQuery] string? s)
        {
            // Sem login de API: o link só abre com a assinatura gerada pelo HELP (não dá para trocar o número)
            if (!AssinaturaHelp.Confere("anexo", codigo.ToString(), s)) return NotFound();

            var cs = _config.GetConnectionString("Connection");

            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync();

            const string sql = @"
SELECT TOP 1
    Imagem,
    NomeImagem,
    ArquivoImagem
FROM TicketChamadoD
WHERE Codigo = @Codigo
  AND Imagem IS NOT NULL;";

            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.Add("@Codigo", SqlDbType.Int).Value = codigo;

            await using var rd = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow);

            if (!await rd.ReadAsync())
                return NotFound("Anexo não encontrado.");

            var bytes = (byte[])rd["Imagem"];
            var nome = rd["NomeImagem"] as string;
            // Já foi para a pasta (MigracaoMidiasService): no banco fica 0x e o caminho em ArquivoImagem
            var fisico = bytes.Length == 0 ? MidiaArquivo.CaminhoFisico(rd["ArquivoImagem"] as string) : null;
            if (bytes.Length == 0 && (fisico == null || !System.IO.File.Exists(fisico)))
                return NotFound("Anexo não encontrado.");

            if (string.IsNullOrWhiteSpace(nome))
                nome = "imagem-whatsapp.jpg";

            var contentType = ObterMimeType(nome);

            // inline → abre no navegador (PDF, imagens, texto)
            // attachment → força download (zip, doc, exe, etc)
            var ext = Path.GetExtension(nome).ToLowerInvariant();
            var disposicao = ext switch
            {
                ".pdf" or ".jpg" or ".jpeg" or ".png" or ".gif"
                or ".webp" or ".bmp" or ".txt" or ".csv"
                or ".xml" or ".json" => "inline",
                _ => "attachment"
            };

            Response.Headers["Content-Disposition"] = $"{disposicao}; filename=\"{nome}\"";
            Response.Headers.CacheControl = "private, max-age=604800";

            if (fisico != null) return PhysicalFile(fisico, contentType, enableRangeProcessing: true);
            return File(bytes, contentType);
        }

        [HttpGet("audio/{codigo:int}")]
        public async Task<IActionResult> ObterAudio(int codigo, [FromQuery] string? s)
        {
            if (!AssinaturaHelp.Confere("audio", codigo.ToString(), s)) return NotFound();

            var cs = _config.GetConnectionString("Connection");

            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync();

            const string sql = @"
SELECT TOP 1
    Audio,
    AudioMimeType,
    AudioFileName,
    ArquivoAudio
FROM TicketChamadoD
WHERE Codigo = @Codigo
  AND Audio IS NOT NULL;";

            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.Add("@Codigo", SqlDbType.Int).Value = codigo;

            await using var rd = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow);

            if (!await rd.ReadAsync())
                return NotFound("Áudio não encontrado.");

            var bytes = (byte[])rd["Audio"];
            var mimeType = rd["AudioMimeType"]?.ToString();

            if (string.IsNullOrWhiteSpace(mimeType))
                mimeType = "audio/mpeg";

            // Já foi para a pasta (MigracaoMidiasService): no banco fica 0x e o caminho em ArquivoAudio
            var fisico = bytes.Length == 0 ? MidiaArquivo.CaminhoFisico(rd["ArquivoAudio"] as string) : null;
            if (bytes.Length == 0 && (fisico == null || !System.IO.File.Exists(fisico)))
                return NotFound("Áudio não encontrado.");

            // Áudio não muda: o navegador guarda e não baixa de novo a cada abertura do ticket.
            // Range: o player pede só o pedaço que precisa e solta a conexão (antes vinha sempre o arquivo todo).
            Response.Headers.CacheControl = "private, max-age=604800";
            if (fisico != null) return PhysicalFile(fisico, mimeType, enableRangeProcessing: true);
            return File(bytes, mimeType, enableRangeProcessing: true);
        }

        [HttpGet("video/{codigo:int}")]
        public async Task<IActionResult> ObterVideo(int codigo, [FromQuery] string? s)
        {
            if (!AssinaturaHelp.Confere("video", codigo.ToString(), s)) return NotFound();

            var cs = _config.GetConnectionString("Connection");

            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync();

            const string sql = @"
SELECT TOP 1
    Video,
    VideoMimeType,
    VideoFileName,
    ArquivoVideo
FROM TicketChamadoD
WHERE Codigo = @Codigo
  AND Video IS NOT NULL;";

            await using var cmd = new SqlCommand(sql, conn);
            cmd.Parameters.Add("@Codigo", SqlDbType.Int).Value = codigo;

            await using var rd = await cmd.ExecuteReaderAsync(CommandBehavior.SingleRow);

            if (!await rd.ReadAsync())
                return NotFound("Vídeo não encontrado.");

            var bytes = (byte[])rd["Video"];
            var mimeType = rd["VideoMimeType"]?.ToString();
            var nome = rd["VideoFileName"]?.ToString() ?? "video.mp4";
            var fisico = bytes.Length == 0 ? MidiaArquivo.CaminhoFisico(rd["ArquivoVideo"] as string) : null;
            if (bytes.Length == 0 && (fisico == null || !System.IO.File.Exists(fisico)))
                return NotFound("Vídeo não encontrado.");

            if (string.IsNullOrWhiteSpace(mimeType))
                mimeType = "video/mp4";

            Response.Headers["Content-Disposition"] = $"inline; filename=\"{nome}\"";
            Response.Headers.CacheControl = "private, max-age=604800";

            if (fisico != null) return PhysicalFile(fisico, mimeType, enableRangeProcessing: true);
            return File(bytes, mimeType, enableRangeProcessing: true);
        }

        private static string ObterMimeType(string? nomeArquivo)
        {
            var ext = Path.GetExtension(nomeArquivo ?? "").ToLowerInvariant();

            return ext switch
            {
                ".png" => "image/png",
                ".gif" => "image/gif",
                ".webp" => "image/webp",
                ".bmp" => "image/bmp",
                ".jpg" => "image/jpeg",
                ".jpeg" => "image/jpeg",
                ".pdf" => "application/pdf",
                ".doc" => "application/msword",
                ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                ".xls" => "application/vnd.ms-excel",
                ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                ".txt" => "text/plain",
                ".csv" => "text/csv",
                ".zip" => "application/zip",
                ".rar" => "application/vnd.rar",
                ".xml" => "application/xml",
                ".json" => "application/json",
                ".pfx" => "application/x-pkcs12",
                ".p12" => "application/x-pkcs12",
                _ => "application/octet-stream"
            };
        }
    }
}