using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using EvolutCRM.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EvolutCRM.Controllers;

[ApiController,Route("api/eli/v1"),EnableRateLimiting("eli")]
public sealed class EliController : ControllerBase
{
    public sealed record Pergunta(string Texto,string? Ultima);
    public sealed record Plano(string Operacao,string Periodo="",int Tutorial=0,string Mensagem="");

    [HttpPost("interpretar"),RequestSizeLimit(4096)]
    public async Task<IActionResult> Interpretar(Pergunta entrada,[FromServices] IServiceProvider servicos)
    {
        if(string.IsNullOrWhiteSpace(entrada.Texto) || entrada.Texto.Length>300 ||
           !Regex.IsMatch(entrada.Texto,@"^[a-z ]+$")) return BadRequest();
        var baseEli=servicos.GetRequiredService<BaseEli>();
        var regras=await baseEli.Publicadas();
        return Ok(Planejar(entrada,regras));
    }

    [HttpPost("assistida"),RequestSizeLimit(4096)]
    public async Task<IActionResult> Assistida(Pergunta entrada,[FromServices] IServiceProvider servicos,CancellationToken ct)
    {
        if(!Guid.TryParseExact(Request.Headers["X-Eli-Passe"].ToString(),"N",out var passe))return Unauthorized();
        if(string.IsNullOrWhiteSpace(entrada.Texto) || entrada.Texto.Length>300 ||
           !Regex.IsMatch(entrada.Texto,@"^[a-z ]+$") || entrada.Ultima?.Length>25)return BadRequest();
        if(Regex.IsMatch(entrada.Texto,@"\b(relatorios?|onde|abrir|imprimir|tutorial|como acessar|como emitir|tela)\b"))
            return Ok(new Plano("Local"));
        return Ok(await servicos.GetRequiredService<EliIaService>().Interpretar(passe,entrada,ct));
    }

    internal static Plano Planejar(Pergunta entrada,IReadOnlyDictionary<string,EnsinoEli> regras)
    {
        var s=entrada.Texto.Trim();
        s=Regex.Replace(s,@"^(?:(?:oi|ola|bom dia|boa tarde|boa noite|eli|por favor|voce pode me dizer|me diga|me diz|eu gostaria de saber|gostaria de saber|poderia me informar|quero saber) )+","");
        s=Regex.Replace(s,@" (por favor|pra mim)$","");
        s=Regex.Replace(s,@"\b(minhas|nossas) vendas\b","vendas");
        s=Regex.Replace(s,@"\b(quanto foi vendido|quanto a gente vendeu|quanto a empresa vendeu|quanto saiu em vendas|como foram as vendas|como estao as vendas)\b","quanto vendi");
        s=Regex.Replace(s,@"\b(quanto a gente lucrou|quanto eu ganhei de lucro)\b","quanto lucrei");
        var periodo=Regex.Match(s,@"\b(hoje|ontem|anteontem|amanha|(?:(?:n?est[ae]|n?ess[ae]|no|na) )?(?:mes|semana)(?: passad[oa]| anterior)?)\b");
        if(Regex.Matches(s,@"\b(hoje|ontem|anteontem|amanha|mes|semana)\b").Count>1 && !s.Contains("mes passado")) return new Plano("Local");
        var chave=periodo.Success ? Regex.Replace(s.Remove(periodo.Index,periodo.Length),@" +"," ").Trim() : s;
        EnsinoEli? regra;
        if(regras.TryGetValue(s,out regra) || regras.TryGetValue(chave,out regra))
        {
            if(regra.Destino.StartsWith("Tela:") && int.TryParse(regra.Destino.Substring(5),out int id))
                return new Plano("Tela","",id,regra.Resposta);
            if(periodo.Value!="amanha" || regra.Destino is "Receber" or "Aberto" or "Recebido" or "Todos")
                return new Plano(regra.Destino,periodo.Value);
        }
        if(s is "oi" or "ola" or "ajuda") return new Plano("Saudacao","",0,"Posso localizar uma tela, consultar valores ou fazer contas. O que você quer saber?");
        if(Regex.IsMatch(s,@"\b(receber|recebi|recebimentos?|recebidos?|recebiveis)\b")) return new Plano("Local");
        if(entrada.Ultima!=null && !Enum.GetNames<ConsultaCentral.Tipo>().Contains(entrada.Ultima))return new Plano("Local");
        var c=ConsultaCentral.Ler(s,DateTime.Today,entrada.Ultima);
        if(c==null || c.Motivo!=null || c.Assunto==ConsultaCentral.Tipo.Receber) return new Plano("Local");
        return new Plano(c.Assunto.ToString(),periodo.Value);
    }
}

internal static class BuscaEli
{
    internal static string Normalizar(string? texto)
    {
        var s=new string((texto??"").ToLowerInvariant().Normalize(NormalizationForm.FormD)
            .Where(c=>CharUnicodeInfo.GetUnicodeCategory(c)!=UnicodeCategory.NonSpacingMark).ToArray());
        return Regex.Replace(s,"[^a-z0-9]+"," ").Trim();
    }
    internal static bool PerguntaSobreOS(string s)=>Regex.IsMatch(s,@"\b(?:ordens?|ordem) de servicos?\b");
}

#nullable disable
    internal sealed class ConsultaCentral
    {
        internal enum Tipo { Vendas, Comparacao, Lucro, Produto, Vendedor, Receber, Pagar, Atrasados, Estoque, Esclarecer }
        internal Tipo Assunto;
        internal DateTime Inicio, Fim, Anterior, FimAnterior;
        internal string Periodo, Motivo;
        internal int Relatorio;
        
        
        private static readonly CultureInfo Br = CultureInfo.GetCultureInfo("pt-BR");

        private static ConsultaCentral Esclarecer(string texto)
        {
            return new ConsultaCentral { Assunto = Tipo.Esclarecer, Motivo = texto };
        }

        // Termos desconhecidos podem ser filtros (cliente, filial, produto, forma de pagamento).
        // É mais seguro pedir esclarecimento do que exibir o total geral como se fosse filtrado.
        private static readonly HashSet<string> Vocabulario = new HashSet<string>((
            "eli oi ola bom boa tarde noite dia por favor me diga diz mostre mostra poderia pode informar informe ver saber quero gostaria preciso " +
            "a ao o os as e em de do da das dos no na nos nas para pra por que eu meu minha meus minhas nosso nossa temos tinha tinhamos tenho ta esta estao " +
            "quanto quanta quantas quantos qual quais quem total valor saldo quantidade qtd resumo ranking foi foram deu tive fiz fizemos teve mais menos maior " +
            "hoje ontem anteontem agora ate ja neste nesse nesta nessa deste desse desta dessa este esse essa mes semana passado passada anterior " +
            "venda vendas vendido vendeu vendi vendemos vendendo faturamento faturei faturamos ticket medio lucro lucrei lucramos margem lucratividade bruto bruta " +
            "receber recebiveis devendo inadimplente inadimplentes devem pagar pagaveis estoque cliente clientes atrasado atrasados vencido vencidos " +
            "produto produtos item itens vendedor vendedores estou estamos comparado comparar compare comparacao relacao versus vs diferenca crescimento " +
            "empresa atual logada periodo contas conta titulos titulo faturado").Split(' '));

        internal static ConsultaCentral Ler(string pergunta, DateTime hoje, string ultima)
        {
            if (BuscaEli.PerguntaSobreOS(pergunta)) return null;
            hoje = hoje.Date;
            var s = BuscaEli.Normalizar(pergunta);
            Func<string,bool> tem = padrao => Regex.IsMatch(s, @"\b(?:" + padrao + @")\b");
            if (tem("como|onde|abrir|tutorial|cadastrar|relatorios?|imprimir|consultar|configurar|calcular|cancelar|emitir|incluir|lancar|dar baixa")) return null;
            bool continuacao = Regex.IsMatch(s,@"^(e )?(hoje|ontem|anteontem|n?ess[ae] (mes|semana)|n?est[ae] (mes|semana)|no mes passado|mes passado|semana passada)$");
            if (continuacao && string.IsNullOrEmpty(ultima)) return null;
            bool venda = tem("vendi|vendemos|vendas?|vendido|vendeu|faturado|faturamento|faturei|faturamos|ticket medio|vendendo");
            bool lucro = tem("lucro|lucrei|lucramos|margem|lucratividade");
            bool receber = tem("receber|recebiveis|devendo|inadimplentes?|me devem");
            bool pagar = tem("pagar|pagaveis");
            bool estoque = tem("estoque");
            if (!continuacao && !venda && !lucro && !receber && !pagar && !estoque) return null;
            if (!continuacao && !tem("quanto|quantas|quantos|qual|quais|quem|total|valor|saldo|faturei|vendi|vendemos|lucrei|hoje|ontem|semana|mes|ticket medio|estou vendendo|resumo|ranking")) return null;
            if (s.Split(' ').Any(t => !Vocabulario.Contains(t)) ||
                tem("por cliente|por vendedor|por produto|por empresa|minhas vendas|meu vendedor|do vendedor|do cliente|do produto|vendi para|vendemos para|por dia|por semana|por mes|mais vendido|maior venda") ||
                (receber && pagar) || ((receber || pagar || estoque) && (venda || lucro)) || (estoque && (receber || pagar)))
                return Esclarecer("Para evitar um total incorreto, consulte um indicador por vez, sem filtros adicionais. Exemplo: quanto vendi hoje?");
            var c = new ConsultaCentral();
            if (continuacao)
            {
                Tipo ultimo;
                if (!Enum.TryParse(ultima,out ultimo) || ultimo == Tipo.Estoque || ultimo == Tipo.Atrasados) return null;
                c.Assunto = ultimo == Tipo.Comparacao ? Tipo.Vendas : ultimo;
            }
            else if (estoque) c.Assunto = Tipo.Estoque;
            else if (receber && tem("inadimplentes?|devendo|me devem|atrasad\\w*|vencid\\w*")) c.Assunto = Tipo.Atrasados;
            else if (pagar || receber) c.Assunto = pagar ? Tipo.Pagar : Tipo.Receber;
            else if (tem("vendedor\\w*|quem vendeu") && !lucro) c.Assunto = Tipo.Vendedor;
            else if (lucro && tem("produtos?|itens?") && tem("mais|maior|ranking")) c.Assunto = Tipo.Produto;
            else if (tem("produtos?|itens?|unidades?|clientes?|vendedor\\w*")) return null;
            else if (lucro) c.Assunto = Tipo.Lucro;
            else if (tem("compar\\w*|mais que|mais do que|menos que|menos do que|em relacao|versus|vs|diferenca|crescimento") ||
                     (tem("mes passado|mes anterior") && tem("este mes|esse mes|neste mes|nesse mes|vendendo"))) c.Assunto = Tipo.Comparacao;
            else c.Assunto = Tipo.Vendas;

            if (c.Assunto == Tipo.Estoque && tem("produto\\w*|item|itens|ontem|mes|semana|reais|de estoque de|estoque de|estoque do|estoque da"))
                return Esclarecer("Posso somar o estoque atual por unidade de medida. Para consultar um item, use a pesquisa de produtos.");
            if (pagar && tem("atrasado|atrasados|vencido|vencidos"))
                return Esclarecer("Informe hoje, ontem, esta semana, semana passada, este mês ou mês passado. Para outros intervalos, use o relatório por período.");
            DateTime mes = new DateTime(hoje.Year, hoje.Month, 1);
            DateTime segunda = hoje.AddDays(-(((int)hoje.DayOfWeek + 6) % 7));
            bool financeiro = c.Assunto == Tipo.Receber || c.Assunto == Tipo.Pagar;
            if (c.Assunto == Tipo.Comparacao)
            {
                if (!tem("mes") || tem("hoje|ontem|semana")) return Esclarecer("Para comparar as vendas, pergunte se este mês vendeu mais que o mês passado.");
                c.Inicio = mes;
                c.Fim = hoje.AddDays(1);
                c.Anterior = mes.AddMonths(-1);
                c.FimAnterior = c.Anterior.AddDays(Math.Min(hoje.Day,DateTime.DaysInMonth(c.Anterior.Year,c.Anterior.Month)));
            }
            else if (c.Assunto == Tipo.Atrasados)
            {
                if (tem("ontem|mes|semana")) return Esclarecer("A lista de inadimplentes considera títulos ainda em aberto com vencimento anterior a hoje.");
                c.Inicio = new DateTime(1753,1,1); c.Fim = hoje;
            }
            else
            {
                if (Regex.Matches(s,@"\b(hoje|ontem|anteontem|mes|semana)\b").Count > 1)
                    return Esclarecer("Consulte um período por vez. Para comparar meses, pergunte se as vendas aumentaram em relação ao mês passado.");
                if (tem("mes"))
                {
                    bool passado = tem("passado|anterior");
                    c.Inicio = passado ? mes.AddMonths(-1) : mes;
                    c.Fim = passado ? mes : financeiro ? mes.AddMonths(1) : hoje.AddDays(1);
                }
                else if (tem("semana"))
                {
                    bool passada = tem("passada|anterior");
                    c.Inicio = passada ? segunda.AddDays(-7) : segunda;
                    c.Fim = passada ? segunda : financeiro ? segunda.AddDays(7) : hoje.AddDays(1);
                }
                else
                {
                    c.Inicio = hoje.AddDays(tem("anteontem") ? -2 : tem("ontem") ? -1 : 0);
                    c.Fim = c.Inicio.AddDays(1);
                }
            }
            c.Periodo = c.Assunto == Tipo.Estoque ? "Posição atual" : c.Assunto == Tipo.Atrasados ?
                "Vencidos até " + hoje.AddDays(-1).ToString("dd/MM/yyyy",Br) : Intervalo(c.Inicio,c.Fim);
            switch (c.Assunto)
            {
                case Tipo.Produto: case Tipo.Vendedor: case Tipo.Lucro: c.Relatorio = 42; break;
                case Tipo.Receber: case Tipo.Atrasados: c.Relatorio = 33; break;
                case Tipo.Pagar: c.Relatorio = 32; break;
                case Tipo.Estoque: c.Relatorio = 57; break;
                default: c.Relatorio = 35; break;
            }
            return c;
        }

        private static string Intervalo(DateTime de, DateTime ate)
        {
            return (ate == de.AddDays(1) ? "" : de.ToString("dd/MM/yyyy",Br) + " a ") + ate.AddDays(-1).ToString("dd/MM/yyyy",Br);
        }

        }
