using EvolutCRM.Models;

namespace EvolutCRM.Services;

public sealed class AgenteComercialAgendaService(AgendaService agenda, AdminService admin, UserState usuario)
{
    public async Task<DateTime?> SugerirAsync(AgenteComercialConfiguracao perfil, DateTime agora,
        DateTime? preferencia, DateTime? ofertaAnterior, bool confirmar, CancellationToken ct)
    {
        var empresa = usuario.CurrentCompanyId;
        if (empresa <= 0)
            return null;

        var usuarios = (await admin.ListarUsuariosCrmAsync()).Select(x => x.Usuario).ToArray();
        var login = IdentificarResponsavel(usuarios, perfil);
        if (login is null || string.Equals(login, "TODOS", StringComparison.OrdinalIgnoreCase))
            return null;

        var ate = agora.Date.AddDays(14);
        var de = agora.Date.AddDays(-1);
        var compromissos = await agenda.CarregarAgendasPeriodoAsync(empresa, de, ate, login);
        if (usuario.CurrentCompanyId != empresa)
            return null;
        var tickets = await agenda.CarregarAgendasTicketsAsync(false, login, de, ate);
        ct.ThrowIfCancellationRequested();
        if (usuario.CurrentCompanyId != empresa)
            return null;
        var ocupados = agenda.MontarTodasAgendasTela(AgendaService.ExpandirAgendas(compromissos, de, ate), tickets)
            .Where(a => a.Status is not ("RESOLVIDO" or "EXCLUIDO" or "CANCELADO"))
            .Select(a => a.DataAgendamento.Date.Add(a.HoraAgendamento))
            .ToArray();
        return EncontrarHorario(perfil, agora, ate, preferencia, ofertaAnterior, confirmar, ocupados);
    }

    internal static string? IdentificarResponsavel(string[] usuarios, AgenteComercialConfiguracao perfil)
    {
        var chave = string.IsNullOrWhiteSpace(perfil.UsuarioAgenda) ? perfil.Responsavel.Trim() : perfil.UsuarioAgenda.Trim();
        var exato = usuarios.FirstOrDefault(u => string.Equals(u.Trim(), chave, StringComparison.OrdinalIgnoreCase));
        if (exato is not null || !string.IsNullOrWhiteSpace(perfil.UsuarioAgenda))
            return exato;

        var parecidos = usuarios.Where(u => u.Trim().StartsWith(chave, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return parecidos.Length == 1 ? parecidos[0] : null;
    }

    internal static string? FeriadoNacional(DateTime data)
    {
        var fixo = (data.Month, data.Day) switch
        {
            (1, 1) => "Confraternização Universal",
            (4, 21) => "Tiradentes",
            (5, 1) => "Dia do Trabalho",
            (9, 7) => "Independência do Brasil",
            (10, 12) => "Nossa Senhora Aparecida",
            (11, 2) => "Finados",
            (11, 15) => "Proclamação da República",
            (11, 20) => "Dia da Consciência Negra",
            (12, 25) => "Natal",
            _ => null
        };
        if (fixo is not null) return fixo;

        // Data da Páscoa gregoriana (algoritmo de Meeus/Jones/Butcher).
        var ano = data.Year;
        var cicloLunar = ano % 19;
        var seculo = ano / 100;
        var anoSeculo = ano % 100;
        var correcaoSolar = seculo / 4;
        var correcaoLunar = (seculo - (seculo + 8) / 25 + 1) / 3;
        var epacta = (19 * cicloLunar + seculo - correcaoSolar - correcaoLunar + 15) % 30;
        var diaSemana = (32 + 2 * (seculo % 4) + 2 * (anoSeculo / 4) - epacta - anoSeculo % 4) % 7;
        var ajuste = (cicloLunar + 11 * epacta + 22 * diaSemana) / 451;
        var indice = epacta + diaSemana - 7 * ajuste + 114;
        var pascoa = new DateTime(ano, indice / 31, indice % 31 + 1);
        return data.Date == pascoa.AddDays(-2) ? "Paixão de Cristo" : null;
    }

    internal static DateTime? EncontrarHorario(AgenteComercialConfiguracao perfil, DateTime agora, DateTime ate,
        DateTime? preferencia, DateTime? ofertaAnterior, bool confirmar, IReadOnlyList<DateTime> ocupados)
    {
        bool Livre(DateTime inicio)
        {
            var fim = inicio.AddHours(1);
            if (inicio <= agora || inicio.Date > ate.Date || !perfil.EmExpediente(inicio)
                || !perfil.EmExpediente(fim.AddTicks(-1)))
                return false;

            if (perfil.TemAlmoco && inicio < inicio.Date.Add(perfil.FimAlmoco.ToTimeSpan())
                && fim > inicio.Date.Add(perfil.InicioAlmoco.ToTimeSpan()))
                return false;

            return !ocupados.Any(ocupado => inicio < ocupado.AddHours(1) && fim > ocupado);
        }

        if (confirmar)
            return ofertaAnterior is DateTime escolhido && Livre(escolhido) ? escolhido : null;

        var primeiro = agora.Date.AddHours(agora.Hour + 1);
        if (ofertaAnterior is DateTime anterior && anterior >= primeiro)
            primeiro = anterior.AddHours(1);

        if (preferencia is DateTime preferida)
        {
            if (preferida.Date > ate.Date) return null;
            var arredondada = preferida.Date.AddHours(preferida.Hour);
            if (arredondada < preferida) arredondada = arredondada.AddHours(1);
            if (arredondada > primeiro) primeiro = arredondada;
        }

        for (var inicio = primeiro; inicio.Date <= ate.Date; inicio = inicio.AddHours(1))
            if (Livre(inicio))
                return inicio;

        return null;
    }
}
