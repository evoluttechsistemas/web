using EvolutCRM.Models;
using EvolutCRM.Services;

namespace EvolutCRM.Mobile
{
    /// <summary>
    /// Agenda do HELP Mobile: ver a própria agenda e a dos colaboradores, criar e finalizar.
    /// Mesma lógica e as mesmas permissões da tela Agendas do HELP (AgendaService / CardService):
    ///   • AGENDAS_VISUALIZAR — abrir a agenda (só as próprias)
    ///   • AGENDAS_VER_TODAS  — ver a agenda dos colaboradores
    ///   • AGENDAS_CRIAR      — criar (para um ou vários usuários, com a regra dos 30 minutos)
    ///   • AGENDAS_FINALIZAR  — finalizar / reabrir
    /// </summary>
    public static class MobileAgendaEndpoints
    {
        public const string PermVer = "AGENDAS_VISUALIZAR";
        public const string PermVerTodas = "AGENDAS_VER_TODAS";
        public const string PermCriar = "AGENDAS_CRIAR";
        public const string PermFinalizar = "AGENDAS_FINALIZAR";

        public static void MapMobileAgenda(this RouteGroupBuilder api)
        {
            var ag = api.MapGroup("/agenda")
                .AddEndpointFilter(async (ctx, next) =>
                {
                    var http = ctx.HttpContext;
                    var u = MobileEndpoints.Contexto(http);
                    var admin = http.RequestServices.GetRequiredService<AdminService>();
                    if (!await admin.UsuarioTemPermissaoAsync(u.Usuario, PermVer))
                        return Results.Json(new MobileAgendaResultado { Mensagem = "Você não tem permissão para ver a agenda." }, statusCode: 403);
                    return await next(ctx);
                });

            // Permissões + usuários (filtro "de quem" e "para quem")
            ag.MapGet("/opcoes", async (HttpContext http, AdminService admin, CardService cards) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var perms = await admin.GetPermissoesUsuarioAsync(u.Usuario);
                var usuarios = (await cards.GetUsuariosAsync(u.CodEmp))
                    .Select(x => (x.Username ?? "").Trim()).Where(x => x.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                return Results.Ok(new MobileAgendaOpcoesDto
                {
                    Eu = u.Usuario,
                    PodeCriar = perms.Contains(PermCriar),
                    PodeFinalizar = perms.Contains(PermFinalizar),
                    VerTodas = perms.Contains(PermVerTodas),
                    Usuarios = usuarios
                });
            });

            // Lista do período (até 31 dias). usuario: vazio = eu, TODOS = todos, ou o nome do colaborador.
            ag.MapGet("", async (HttpContext http, string? de, string? ate, string? usuario, string? status,
                AdminService admin, AgendaService agendas) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var inicio = LerData(de) ?? DateTime.Today;
                var fim = LerData(ate) ?? inicio.AddDays(6);
                if (fim < inicio) (inicio, fim) = (fim, inicio);
                if ((fim - inicio).Days > 30) fim = inicio.AddDays(30);

                var verTodas = await admin.UsuarioTemPermissaoAsync(u.Usuario, PermVerTodas);
                var todas = await CarregarAsync(agendas, u, verTodas, inicio, fim);

                // Sem "Ver todas as agendas": só as minhas, qualquer que seja o filtro
                var alvo = (usuario ?? "").Trim().ToUpperInvariant();
                IEnumerable<AgendaModel> lista = todas;
                if (!verTodas || alvo.Length == 0) lista = lista.Where(a => Igual(a.Usuario, u.Usuario));
                else if (alvo != "TODOS") lista = lista.Where(a => Igual(a.Usuario, alvo));

                lista = (status ?? "PENDENTE").ToUpperInvariant() switch
                {
                    "RESOLVIDO" => lista.Where(a => a.Status == "RESOLVIDO"),
                    "TODOS" => lista,
                    _ => lista.Where(a => a.Status != "RESOLVIDO")
                };

                return Results.Ok(lista
                    .OrderBy(a => a.DataAgendamento.Date).ThenBy(a => a.HoraAgendamento)
                    .Select(ParaDto).ToList());
            });

            // Clientes para agenda do tipo Cliente
            ag.MapGet("/clientes", async (HttpContext http, string? busca, CardService cards) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var termo = (busca ?? "").Trim();
                if (termo.Length < 3) return Results.Ok(new List<MobileClienteDto>());
                var lista = await cards.BuscarClientesAsync(termo, u.CodEmp);
                return Results.Ok(lista.Take(30).Select(c => new MobileClienteDto
                {
                    Codigo = c.Codigo,
                    Nome = string.IsNullOrWhiteSpace(c.Apelido) ? c.Nome : $"{c.Nome} ({c.Apelido})"
                }).ToList());
            });

            // Criar (um ou vários usuários), igual ao botão "Nova agenda" do HELP
            ag.MapPost("", async (HttpContext http, MobileAgendaCriarRequest req, AdminService admin,
                AgendaService agendas, CardService cards) =>
            {
                var u = MobileEndpoints.Contexto(http);
                if (!await admin.UsuarioTemPermissaoAsync(u.Usuario, PermCriar))
                    return Erro("Você não tem permissão para criar agendas.", 403);

                var tipo = req.Tipo == "CLIENTE" ? "CLIENTE" : "Evolut";
                var descricao = (req.Descricao ?? "").Trim();
                if (descricao.Length == 0) return Erro("Descrição é obrigatória.");
                if (descricao.Length > 200) descricao = descricao[..200];
                if (tipo == "CLIENTE" && !(req.CodCliente > 0)) return Erro("Escolha o cliente da agenda.");
                if (!TimeSpan.TryParse(req.Hora, out var hora) || hora < TimeSpan.Zero || hora >= TimeSpan.FromDays(1))
                    return Erro("Hora inválida.");
                if (req.Data.Date < DateTime.Today.AddYears(-1) || req.Data.Date > DateTime.Today.AddYears(2))
                    return Erro("Data inválida.");

                var validos = (await cards.GetUsuariosAsync(u.CodEmp))
                    .Select(x => (x.Username ?? "").Trim()).Where(x => x.Length > 0).ToList();
                var destinos = validos.Where(v => (req.Usuarios ?? new()).Any(r => Igual(r, v))).ToList();
                if (destinos.Count == 0) return Erro("Selecione pelo menos um usuário.");

                var agenda = new AgendaModel
                {
                    Origem = tipo,
                    Descricao = descricao,
                    DataAgendamento = req.Data.Date,
                    HoraAgendamento = new TimeSpan(hora.Hours, hora.Minutes, 0),
                    CodEmp = u.CodEmp,
                    CodCliente = tipo == "CLIENTE" ? req.CodCliente!.Value : 0,
                    NomeCliente = tipo == "CLIENTE" ? (req.NomeCliente ?? "").Trim() : "",
                    Status = "AGENDADO",
                    TipoRepeticao = "UmaVez",
                    GrupoAgenda = destinos.Count > 1 ? Guid.NewGuid() : null
                };

                // Regra dos 30 minutos (com as agendas de ticket de todos, como no HELP)
                var dia = agenda.DataAgendamento;
                var baseConflito = agendas.MontarTodasAgendasTela(
                    AgendaService.ExpandirAgendas(await agendas.CarregarAgendasPeriodoAsync(u.CodEmp, dia, dia), dia, dia),
                    await agendas.CarregarAgendasTicketsAsync(true, u.Usuario, dia, dia));
                var emConflito = new List<string>();
                foreach (var usuario in destinos)
                {
                    agenda.Usuario = usuario;
                    if (!string.IsNullOrWhiteSpace(agendas.ValidarConflitoAgenda(agenda, baseConflito, false)))
                        emConflito.Add(usuario);
                }
                if (emConflito.Count > 0)
                    return Erro($"Já existe agenda a menos de 30 minutos desse horário para: {string.Join(", ", emConflito)}. " +
                                "Escolha outro horário ou desmarque esses usuários.");

                var jaExistiam = new List<string>();
                foreach (var usuario in destinos)
                {
                    agenda.Usuario = usuario;
                    if (!await agendas.SalvarAgendaAsync(agenda, false)) jaExistiam.Add(usuario);
                }
                if (jaExistiam.Count == destinos.Count)
                    return Erro("Essa agenda já existe (mesma descrição, data e hora). Não foi criada de novo.");

                var criadas = destinos.Count - jaExistiam.Count;
                return Results.Ok(new MobileAgendaResultado
                {
                    Ok = true,
                    Mensagem = jaExistiam.Count > 0
                        ? $"Agenda criada para {criadas} usuário(s). Já existia para: {string.Join(", ", jaExistiam)}."
                        : criadas > 1 ? $"Agenda criada para {criadas} usuários." : "Agenda criada."
                });
            });

            ag.MapPost("/finalizar", async (HttpContext http, MobileAgendaAcaoRequest req, AdminService admin, AgendaService agendas) =>
            {
                var u = MobileEndpoints.Contexto(http);
                var (item, banco, erro) = await AcharAsync(http, req, admin, agendas);
                if (erro != null) return erro;
                if (item!.Status == "RESOLVIDO") return Results.Ok(new MobileAgendaResultado { Ok = true, Mensagem = "Já estava finalizada." });
                if (AgendaService.EhMestreRepeticao(item)) return Erro("Esta é a regra da repetição: finalize o dia pela lista.");

                var codigo = await agendas.FinalizarAgendaAsync(item, banco!, u.Usuario);
                return codigo > 0
                    ? Results.Ok(new MobileAgendaResultado { Ok = true, Mensagem = "Agenda finalizada." })
                    : Erro("Não foi possível finalizar esta agenda.");
            });

            ag.MapPost("/reabrir", async (HttpContext http, MobileAgendaAcaoRequest req, AdminService admin, AgendaService agendas) =>
            {
                var (item, _, erro) = await AcharAsync(http, req, admin, agendas);
                if (erro != null) return erro;
                if (item!.Status != "RESOLVIDO") return Results.Ok(new MobileAgendaResultado { Ok = true, Mensagem = "Já estava pendente." });
                await agendas.ReabrirAgendaAsync(item.Origem, item.Codigo);
                return Results.Ok(new MobileAgendaResultado { Ok = true, Mensagem = "Agenda reaberta." });
            });
        }

        // ───────────────────────── apoio ─────────────────────────

        private static async Task<List<AgendaModel>> CarregarAsync(AgendaService agendas, MobileUsuarioContexto u,
            bool verTodas, DateTime de, DateTime ate)
        {
            var banco = await agendas.CarregarAgendasPeriodoAsync(u.CodEmp, de, ate);
            var tickets = await agendas.CarregarAgendasTicketsAsync(verTodas, u.Usuario, de, ate);
            return agendas.MontarTodasAgendasTela(AgendaService.ExpandirAgendas(banco, de, ate), tickets)
                .Where(a => a.DataAgendamento.Date >= de.Date && a.DataAgendamento.Date <= ate.Date)
                .ToList();
        }

        /// <summary>Acha a agenda do dia pedida (e confere se o usuário pode mexer nela).</summary>
        private static async Task<(AgendaModel? Item, List<AgendaModel>? Banco, IResult? Erro)> AcharAsync(
            HttpContext http, MobileAgendaAcaoRequest req, AdminService admin, AgendaService agendas)
        {
            var u = MobileEndpoints.Contexto(http);
            var perms = await admin.GetPermissoesUsuarioAsync(u.Usuario);
            if (!perms.Contains(PermFinalizar))
                return (null, null, Erro("Você não tem permissão para finalizar agendas.", 403));

            var dia = req.Data.Date;
            var banco = await agendas.CarregarAgendasPeriodoAsync(u.CodEmp, dia, dia);
            var tickets = await agendas.CarregarAgendasTicketsAsync(true, u.Usuario, dia, dia);
            var todas = agendas.MontarTodasAgendasTela(AgendaService.ExpandirAgendas(banco, dia, dia), tickets);
            var item = todas.FirstOrDefault(a => a.Codigo == req.Codigo
                && string.Equals(a.Origem ?? "", req.Origem ?? "", StringComparison.OrdinalIgnoreCase)
                && a.DataAgendamento.Date == dia);
            if (item == null) return (null, null, Erro("Agenda não encontrada. Atualize a lista.", 404));
            if (!perms.Contains(PermVerTodas) && !Igual(item.Usuario, u.Usuario))
                return (null, null, Erro("Esta agenda é de outro usuário.", 403));
            return (item, banco, null);
        }

        private static MobileAgendaItemDto ParaDto(AgendaModel a) => new()
        {
            Chave = $"{a.Origem}-{a.Codigo}-{a.DataAgendamento:yyyyMMdd}",
            Codigo = a.Codigo,
            Origem = a.Origem ?? "",
            DataHora = a.DataAgendamento.Date.Add(a.HoraAgendamento),
            Descricao = a.Descricao ?? "",
            Usuario = (a.Usuario ?? "").Trim(),
            Resolvida = a.Status == "RESOLVIDO",
            ResolvidoPor = a.ResolvidoPor,
            ResolvidoEm = a.ResolvidoEm,
            Cliente = a.Origem == "TICKET" ? "" : (string.IsNullOrWhiteSpace(a.ApelidoCliente) ? a.NomeCliente ?? "" : a.ApelidoCliente),
            Telefone = a.NumeroTelefone ?? "",
            CodTicket = a.Origem == "TICKET" ? a.AgendaPaiCodigo : null,
            Repeticao = a.EhOcorrenciaGerada
        };

        private static DateTime? LerData(string? s) =>
            DateTime.TryParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var d) ? d.Date : null;

        private static bool Igual(string? a, string? b) =>
            string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

        private static IResult Erro(string mensagem, int status = 400) =>
            Results.Json(new MobileAgendaResultado { Ok = false, Mensagem = mensagem }, statusCode: status);
    }
}
