using System.Text.Json;
using EvolutCRM.Models;
using EvolutCRM.Services;
using Microsoft.AspNetCore.Mvc;

namespace EvolutCRM.Mobile
{
    /// <summary>
    /// Chat interno da equipe no HELP Mobile. Só "porta de entrada": as regras e as tabelas são as mesmas
    /// da tela Chat Interno do HELP (ChatInternoService). O que um manda pelo celular aparece no HELP
    /// do computador e vice-versa.
    ///
    /// Diferenças de propósito em relação à tela do computador:
    ///  - o celular NÃO marca o usuário como online (isso conta para a distribuição de tickets do HELP);
    ///  - arquivos aceitos só de tipos comuns (imagem, PDF, Office, texto, zip), porque ficam públicos
    ///    em /chat-uploads e um .html, por exemplo, viraria uma página dentro do domínio do HELP.
    /// </summary>
    public static class MobileChatEndpoints
    {
        private const int LimitePadrao = 60;
        private const int MaxTexto = 4000;
        private const long MaxArquivo = 10 * 1024 * 1024;

        private static readonly HashSet<string> ExtensoesPermitidas = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".gif", ".webp", ".heic", ".bmp",
            ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".odt", ".ods",
            ".txt", ".csv", ".xml", ".zip", ".rar", ".7z", ".mp3", ".ogg", ".m4a", ".mp4", ".mov"
        };

        private static readonly HashSet<string> EmojisPermitidos = new() { "👍", "❤️", "😂", "😮", "😢", "🙏" };

        public static void MapMobileChat(this RouteGroupBuilder api)
        {
            var chat = api.MapGroup("/chat");

            // Conversas ativas do usuário (mesma lista da tela Chat Interno)
            chat.MapGet("/conversas", async (HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                var conversas = await cs.ObterConversasAsync(u.Usuario, emp);
                var online = await OnlineAsync(cs, u.Usuario, emp);
                return Results.Ok(conversas.Select(c => ParaDto(c, u.Usuario, online)).ToList());
            });

            // Colegas para iniciar conversa / montar grupo
            chat.MapGet("/usuarios", async (HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var lista = await cs.ObterUsuariosAtivosAsync(u.Usuario, u.CodEmp.ToString());
                return Results.Ok(lista
                    .OrderByDescending(x => x.Online).ThenBy(x => x.Usuario)
                    .Select(x => new MobileChatUsuarioDto { Usuario = x.Usuario, Online = x.Online })
                    .ToList());
            });

            // Total de não lidas (menu / topo da lista de tickets)
            chat.MapGet("/resumo", async (HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                return Results.Ok(new MobileChatResumoDto
                {
                    NaoLidas = await cs.ObterQuantidadeMensagensNaoLidasAsync(u.Usuario, u.CodEmp.ToString())
                });
            });

            // Conversa individual: abre a existente ou cria
            chat.MapPost("/conversas", async (MobileChatNovaConversaRequest req, HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                var destino = (req.Usuario ?? "").Trim();
                var colegas = await cs.ObterUsuariosAtivosAsync(u.Usuario, emp);
                if (!colegas.Any(c => c.Usuario.Equals(destino, StringComparison.OrdinalIgnoreCase)))
                    return Falha("Usuário não encontrado na equipe.");

                var cod = await cs.CriarConversaIndividualAsync(u.Usuario, destino, emp);
                return Results.Ok(new MobileChatCodigoDto { Codigo = cod });
            });

            chat.MapPost("/grupos", async (MobileChatGrupoRequest req, HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                var nome = (req.Nome ?? "").Trim();
                if (nome.Length == 0) return Falha("Informe o nome do grupo.");
                if (nome.Length > 100) nome = nome[..100];

                // Só colegas da mesma empresa (não confia na lista que veio do app)
                var colegas = (await cs.ObterUsuariosAtivosAsync(u.Usuario, emp))
                    .Select(c => c.Usuario.ToUpperInvariant()).ToHashSet();
                var membros = (req.Usuarios ?? new()).Select(x => (x ?? "").Trim().ToUpperInvariant())
                    .Where(colegas.Contains).Distinct().ToList();
                if (membros.Count == 0) return Falha("Escolha pelo menos uma pessoa para o grupo.");

                var cod = await cs.CriarGrupoAsync(u.Usuario, nome, membros, emp);
                return Results.Ok(new MobileChatCodigoDto { Codigo = cod });
            });

            // Abrir: cabeçalho + últimas mensagens + marca como lida, numa chamada só
            chat.MapGet("/conversas/{id:int}/abrir", async (int id, int? limite, HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                var conv = (await cs.ObterConversasAsync(u.Usuario, emp)).FirstOrDefault(c => c.Codigo == id);
                if (conv == null) return Results.NotFound();

                var qtd = Math.Clamp(limite ?? LimitePadrao, 10, 300);
                var msgs = await cs.ObterMensagensFaixaAsync(id, u.Usuario, emp, null, null, qtd + 1, false);
                var temMais = msgs.Count > qtd;
                if (temMais) msgs = msgs.Skip(1).ToList();

                await cs.MarcarConversaComoLidaAsync(id, u.Usuario, emp);
                var online = await OnlineAsync(cs, u.Usuario, emp);
                conv.MensagensNaoLidas = 0;

                return Results.Ok(new MobileChatAbrirDto
                {
                    Conversa = ParaDto(conv, u.Usuario, online),
                    Mensagens = msgs.Select(MensagemDto).ToList(),
                    TemMais = temMais
                });
            });

            // Anteriores (rolar para cima)
            chat.MapGet("/conversas/{id:int}/mensagens", async (int id, int antes, int? limite, HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                if (!await cs.EhParticipanteAsync(id, u.Usuario, emp)) return Results.NotFound();
                var qtd = Math.Clamp(limite ?? LimitePadrao, 10, 300);
                var msgs = await cs.ObterMensagensFaixaAsync(id, u.Usuario, emp, antes, null, qtd, false);
                return Results.Ok(msgs.Select(MensagemDto).ToList());
            });

            // A cada poucos segundos com a conversa aberta: mensagens a partir de ?desde (novas e mudanças
            // de leitura/reação/exclusão das que estão na tela) + quem está digitando
            chat.MapGet("/conversas/{id:int}/atualizacoes", async (int id, int desde, HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                if (!await cs.EhParticipanteAsync(id, u.Usuario, emp))
                    return Results.Ok(new MobileChatAtualizacaoDto { Ativa = false });

                var msgs = await cs.ObterMensagensFaixaAsync(id, u.Usuario, emp, null, Math.Max(desde, 0), 300, true);
                var digitando = await cs.ObterQuemEstaDigitandoAsync(id, u.Usuario, emp);
                return Results.Ok(new MobileChatAtualizacaoDto
                {
                    Mensagens = msgs.Select(MensagemDto).ToList(),
                    Digitando = digitando
                });
            });

            chat.MapPost("/conversas/{id:int}/lido", async (int id, HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                if (!await cs.EhParticipanteAsync(id, u.Usuario, emp)) return Results.NotFound();
                await cs.MarcarConversaComoLidaAsync(id, u.Usuario, emp);
                return Results.Ok();
            });

            chat.MapPost("/conversas/{id:int}/digitando", async (int id, MobileChatDigitandoRequest req, HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                if (!await cs.EhParticipanteAsync(id, u.Usuario, emp)) return Results.NotFound();
                await cs.SalvarDigitandoAsync(u.Usuario, id, req.Digitando, emp);
                return Results.Ok();
            });

            // Texto (com resposta a uma mensagem, opcional)
            chat.MapPost("/conversas/{id:int}/mensagens", async (int id, MobileChatEnviarRequest req, HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                var texto = (req.Texto ?? "").Trim();
                if (texto.Length == 0) return Falha("Mensagem vazia.");
                if (texto.Length > MaxTexto) return Falha($"Mensagem muito longa (máximo {MaxTexto} caracteres).");
                if (!await cs.EhParticipanteAsync(id, u.Usuario, emp)) return Falha("Conversa encerrada ou você não participa dela.");

                // A citação vem do banco (não do app): mesma conversa, texto e autor originais
                ChatInternoMensagemModel? resp = null;
                if (req.RespostaCodigo is > 0)
                {
                    var conv = await cs.ConversaDaMensagemAsync(req.RespostaCodigo.Value, emp);
                    if (conv == id)
                        resp = (await cs.ObterMensagensFaixaAsync(id, u.Usuario, emp, req.RespostaCodigo.Value + 1, req.RespostaCodigo.Value, 1, false))
                            .FirstOrDefault();
                }

                var cod = await cs.EnviarMensagemAsync(id, u.Usuario, texto, emp,
                    respostaCodigo: resp?.Codigo,
                    respostaUsuario: resp?.Usuario,
                    respostaTexto: resp == null ? null : ResumoCitacao(resp));
                if (cod <= 0) return Falha("Conversa encerrada ou você não participa dela.");

                await cs.SalvarDigitandoAsync(u.Usuario, id, false, emp);
                return Results.Ok(new MobileChatCodigoDto { Codigo = cod });
            });

            // Imagem ou arquivo (mesmo lugar da tela do computador: wwwroot/chat-uploads)
            chat.MapPost("/conversas/{id:int}/arquivo", async (int id, HttpContext http, [FromForm] IFormFile arquivo, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                if (arquivo == null || arquivo.Length == 0) return Falha("Arquivo vazio.");
                if (arquivo.Length > MaxArquivo) return Falha("Arquivo maior que 10 MB.");

                var nome = Path.GetFileName(arquivo.FileName ?? "arquivo");
                var ext = Path.GetExtension(nome);
                if (!ExtensoesPermitidas.Contains(ext))
                    return Falha("Tipo de arquivo não permitido no chat. Envie imagem, PDF, documento do Office, texto ou zip.");
                if (!await cs.EhParticipanteAsync(id, u.Usuario, emp)) return Falha("Conversa encerrada ou você não participa dela.");

                var mime = string.IsNullOrWhiteSpace(arquivo.ContentType) ? "application/octet-stream" : arquivo.ContentType;
                var ehImagem = mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && ext is not ".heic";

                await using var stream = arquivo.OpenReadStream();
                var (url, nomeArq, tipoMime, tamanho) = await cs.SalvarArquivoAsync(stream, nome, mime);
                var cod = await cs.EnviarMensagemAsync(id, u.Usuario, "", emp,
                    tipo: ehImagem ? "IMAGE" : "FILE",
                    arquivoNome: nomeArq, arquivoUrl: url, arquivoMime: tipoMime, arquivoTamanho: tamanho);
                if (cod <= 0) return Falha("Conversa encerrada ou você não participa dela.");
                return Results.Ok(new MobileChatCodigoDto { Codigo = cod });
            })
            .DisableAntiforgery();

            // Apagar a própria mensagem (o service só apaga se o autor for o usuário)
            chat.MapPost("/mensagens/{cod:int}/excluir", async (int cod, HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                var conv = await cs.ConversaDaMensagemAsync(cod, emp);
                if (conv == null || !await cs.EhParticipanteAsync(conv.Value, u.Usuario, emp)) return Results.NotFound();
                await cs.ExcluirMensagemAsync(cod, u.Usuario, emp);
                return Results.Ok();
            });

            // Reação (toca de novo no mesmo emoji = tira)
            chat.MapPost("/mensagens/{cod:int}/reagir", async (int cod, MobileChatReagirRequest req, HttpContext http, ChatInternoService cs) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var emp = u.CodEmp.ToString();
                if (!EmojisPermitidos.Contains(req.Emoji ?? "")) return Falha("Reação inválida.");
                var conv = await cs.ConversaDaMensagemAsync(cod, emp);
                if (conv == null || !await cs.EhParticipanteAsync(conv.Value, u.Usuario, emp)) return Results.NotFound();
                await cs.ReagirMensagemAsync(cod, u.Usuario, req.Emoji!, emp);
                return Results.Ok();
            });
        }

        // ───────────── Helpers ─────────────

        private static IResult Falha(string mensagem) =>
            Results.BadRequest(new MobileEnviarResponse { Sucesso = false, Mensagem = mensagem });

        private static async Task<HashSet<string>> OnlineAsync(ChatInternoService cs, string usuario, string emp) =>
            (await cs.ObterUsuariosAtivosAsync(usuario, emp))
                .Where(x => x.Online).Select(x => x.Usuario.ToUpperInvariant()).ToHashSet();

        private static MobileChatConversaDto ParaDto(ChatInternoConversaModel c, string eu, HashSet<string> online)
        {
            var grupo = c.ChatTipo == "GRUPO";
            var participantes = c.Participantes.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var tipo = c.UltimaMsgTipo switch { "IMAGE" => "imagem", "FILE" => "arquivo", _ => "texto" };
            return new MobileChatConversaDto
            {
                Codigo = c.Codigo,
                Grupo = grupo,
                Titulo = c.Titulo,
                Participantes = participantes,
                Previa = c.UltimaAnotacao.Length > 160 ? c.UltimaAnotacao[..160] + "…" : c.UltimaAnotacao,
                PreviaTipo = tipo,
                PreviaUsuario = c.UltimoUsuario ?? "",
                DataHora = c.UltimaMensagem,
                NaoLidas = c.MensagensNaoLidas,
                Online = !grupo && online.Contains(c.Titulo.Trim().ToUpperInvariant())
            };
        }

        private static MobileChatMensagemDto MensagemDto(ChatInternoMensagemModel m) => new()
        {
            Codigo = m.Codigo,
            Usuario = m.Usuario,
            Minha = m.MinhaMensagem,
            Tipo = m.Tipo,
            Texto = m.Excluida ? "" : m.Texto,
            DataHora = m.DataHora,
            Excluida = m.Excluida,
            Lida = m.Lida,
            ArquivoNome = m.Excluida ? null : m.ArquivoNome,
            ArquivoUrl = m.Excluida ? null : m.ArquivoUrl,
            ArquivoMime = m.Excluida ? null : m.ArquivoMime,
            ArquivoTamanho = m.Excluida ? null : m.ArquivoTamanho,
            RespostaCodigo = m.RespostaCodigo,
            RespostaUsuario = m.RespostaUsuario,
            RespostaTexto = m.RespostaTexto,
            Reacoes = LerReacoes(m.Reacoes)
        };

        private static Dictionary<string, List<string>> LerReacoes(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new();
            try { return JsonSerializer.Deserialize<Dictionary<string, List<string>>>(json) ?? new(); }
            catch { return new(); }
        }

        private static string ResumoCitacao(ChatInternoMensagemModel m)
        {
            if (m.Tipo == "IMAGE") return "📷 Imagem";
            if (m.Tipo == "FILE") return "📎 " + (m.ArquivoNome ?? "Arquivo");
            return m.Texto.Length > 200 ? m.Texto[..200] + "…" : m.Texto;
        }
    }
}
