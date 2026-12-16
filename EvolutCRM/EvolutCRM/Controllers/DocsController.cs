using EvolutCRM.Models;
using EvolutCRM.Services;
using Microsoft.AspNetCore.Mvc;
using System.Text.RegularExpressions;

namespace EvolutCRM.Controllers
{
    /// <summary>
    /// API pública das documentações (para o site), no mesmo jeito da API do blog (/api/posts).
    /// Só sai documentação PUBLICADA e PÚBLICA: as internas nunca aparecem aqui.
    ///   GET /api/docs                     → lista (sem conteúdo). Filtros: ?categoria= &amp;sistema= &amp;codEmp=
    ///   GET /api/docs/categorias          → categorias com a quantidade de documentações
    ///   GET /api/docs/{slug}              → documentação completa (HTML pronto)
    ///   GET /api/docs/{codEmp}/{slug}     → idem, de outra empresa
    ///   GET /api/docs/search?q=           → busca (já existia)
    /// </summary>
    [ApiController]
    [Route("api/docs")]
    public class DocsController : ControllerBase
    {
        // Empresa dona da central de ajuda pública (EvolutTech)
        private const int CodEmpPadrao = 2;

        private readonly DocService _docService;
        private readonly DocumentacaoService _documentacao;

        public DocsController(DocService docService, DocumentacaoService documentacao)
        {
            _docService = docService;
            _documentacao = documentacao;
        }

        [HttpGet("")]
        [ResponseCache(Duration = 300)]
        public async Task<ActionResult<List<DocPublicaItem>>> Listar(
            [FromQuery] string? categoria, [FromQuery] string? sistema, [FromQuery] int codEmp = CodEmpPadrao)
        {
            var docs = await _documentacao.ListarAsync(codEmp, somentePublicados: true);

            var filtrados = docs
                .Where(d => d.Publicado == "S" && d.Visibilidade == "P") // garantia extra
                .Where(d => string.IsNullOrWhiteSpace(categoria) || d.Categoria.Trim().Equals(categoria.Trim(), StringComparison.OrdinalIgnoreCase))
                .Where(d => string.IsNullOrWhiteSpace(sistema) || d.Sistema.Trim().Equals(sistema.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(d => Item<DocPublicaItem>(d))
                .ToList();

            return Ok(filtrados);
        }

        [HttpGet("categorias")]
        [ResponseCache(Duration = 300)]
        public async Task<ActionResult<List<DocCategoria>>> Categorias([FromQuery] int codEmp = CodEmpPadrao)
        {
            var docs = await _documentacao.ListarAsync(codEmp, somentePublicados: true);

            return Ok(docs
                .Where(d => d.Publicado == "S" && d.Visibilidade == "P")
                .GroupBy(d => d.Categoria.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => new DocCategoria { Categoria = g.First().Categoria.Trim(), Quantidade = g.Count() })
                .OrderBy(c => c.Categoria)
                .ToList());
        }

        [HttpGet("{slug}")]
        [ResponseCache(Duration = 300)]
        public Task<ActionResult<DocPublica>> PorSlug(string slug) => Completa(CodEmpPadrao, slug);

        [HttpGet("{codEmp:int}/{slug}")]
        [ResponseCache(Duration = 300)]
        public Task<ActionResult<DocPublica>> PorEmpresaESlug(int codEmp, string slug) => Completa(codEmp, slug);

        private async Task<ActionResult<DocPublica>> Completa(int codEmp, string slug)
        {
            if (string.IsNullOrWhiteSpace(slug)) return NotFound();

            // Só encontra publicada E pública
            var d = await _documentacao.BuscarPublicadoPorSlugAsync(slug.Trim(), codEmp);
            if (d == null || d.Publicado != "S" || d.Visibilidade != "P") return NotFound();

            var doc = Item<DocPublica>(d);
            doc.Conteudo = string.Concat(d.Blocos
                .OrderBy(b => b.Ordem)
                .Where(b => !string.IsNullOrWhiteSpace(b.Conteudo))
                .Select(b => "<section class=\"doc-bloco\">" + HtmlPublico(b.Conteudo) + "</section>"));

            return Ok(doc);
        }

        [HttpGet("search")]
        public async Task<ActionResult<List<DocSearchItem>>> Search([FromQuery] string q)
        {
            if (string.IsNullOrWhiteSpace(q) || q.Trim().Length < 3)
                return Ok(new List<DocSearchItem>());

            // Rota pública: só documentações públicas (as internas ficam só para a equipe e a IA)
            var docs = await _docService.SearchAsync(q.Trim(), top: 10, CancellationToken.None, somentePublicas: true);

            var result = docs.Select(d =>
            {
                var textoLimpo = StripHtml(d.Content ?? "");

                return new DocSearchItem
                {
                    Id = d.Id,
                    CodEmp = d.CodEmp,
                    Title = d.Title ?? "",
                    Slug = d.Slug ?? "",
                    Preview = textoLimpo.Length > 160
                        ? textoLimpo.Substring(0, 160) + "..."
                        : textoLimpo,
                    Url = $"https://help.evoluttech.com/curso-tutorial/{d.CodEmp}/{d.Slug}"
                };
            }).ToList();

            return Ok(result);
        }

        // ── apoio ──

        private string UrlBase => $"{Request.Scheme}://{Request.Host}";

        private T Item<T>(DocumentacaoTutorialModel d) where T : DocPublicaItem, new() => new T
        {
            Id = d.Codigo,
            CodEmp = d.CodEmp,
            Titulo = d.Titulo,
            Slug = d.Slug,
            Descricao = d.Descricao,
            Categoria = d.Categoria.Trim(),
            Sistema = d.Sistema.Trim(),
            Ordem = d.Ordem,
            Imagem = d.CapaUrl is { } capa ? (capa.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? capa : UrlBase + capa) : null,
            DataCriacao = d.DataHoraCriacao,
            DataAtualizacao = d.DataHoraAlteracao,
            Url = $"{UrlBase}/curso-tutorial/{d.CodEmp}/{d.Slug}"
        };

        // Mesmo HTML da central de ajuda (CursoTutorial): tira os controles do editor e limpa
        // (sem scripts, eventos, formulários). Endereços relativos viram completos para outro site.
        private string HtmlPublico(string conteudo)
        {
            var html = conteudo;
            html = Regex.Replace(html, @"<div class=""de-img-controls"">[\s\S]*?</div>", "", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<div class=""de-resize-handle"">[\s\S]*?</div>", "", RegexOptions.IgnoreCase);
            html = Regex.Replace(html, @"<div class=""de-video-controls"">[\s\S]*?</div>", "", RegexOptions.IgnoreCase);
            return HtmlSeguro.Limpar(html, UrlBase + "/");
        }

        private static string StripHtml(string html)
        {
            if (string.IsNullOrWhiteSpace(html))
                return "";

            var semTags = Regex.Replace(html, "<.*?>", " ");
            semTags = System.Net.WebUtility.HtmlDecode(semTags);
            semTags = Regex.Replace(semTags, @"\s+", " ");

            return semTags.Trim();
        }
    }
}
