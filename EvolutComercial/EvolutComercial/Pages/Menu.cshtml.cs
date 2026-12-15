using EvolutComercial.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using System.Globalization;

namespace EvolutComercial.Pages;

[Authorize, ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class MenuModel(UsuarioService usuarios,ILogger<MenuModel> log) : PageModel
{
    public Acesso? Direitos {get;private set;}
    public bool Relatorio {get;private set;}
    public string? Aviso {get;private set;}
    public string Documento {get;private set;}="";
    public Escolha[] Empresas {get;private set;}=[];
    public Escolha[] Secoes {get;private set;}=[];
    public PainelGeral? Geral {get;private set;}
    public Relatorio? Semana {get;private set;}
    public DateTime Hoje {get;}=TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTime.UtcNow,"E. South America Standard Time").Date;
    public static readonly CultureInfo Br=CultureInfo.GetCultureInfo("pt-BR");
    public string Inicio {get;private set;}="";
    public string Fim {get;private set;}="";
    public string Detalhe {get;private set;}="produto";
    public static string Data(DateTime dia)=>dia.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);

    private async Task<IActionResult> Ler(Func<SqlConnection,Acesso,CancellationToken,Task<IActionResult>> acao,bool tela=false)
    {
        var ct=HttpContext.RequestAborted;
        try { return await usuarios.ComLoja(User,ct,(db,a)=>acao(db,a,ct)); }
        catch(SessaoInvalida){
            await HttpContext.SignOutAsync();
            if(tela) return RedirectToPage("/Index");
            return Unauthorized();
        }
        catch(UnauthorizedAccessException){return StatusCode(403);}
        catch(FiltroInvalido ex){return BadRequest(ex.Message);}
        catch(Exception ex) when(!ct.IsCancellationRequested){
            log.LogWarning("Consulta Comercial. Tipo {Tipo}, SQL {Codigo}",ex.GetType().Name,(ex as SqlException)?.Number);
            if(!tela) return StatusCode(503);
            Response.StatusCode=503;
            Aviso="Não foi possível consultar o servidor da empresa. Tente novamente.";
            return Page();
        }
    }

    public Task<IActionResult> OnGetAsync(string? item,string? periodo,string? dia,int? ano)=>Ler(async(db,a,ct)=>{
        Direitos=a;
        var doc=User.FindFirst("CNPJ")!.Value;
        Documento=$"{doc[..2]}.{doc[2..5]}.{doc[5..8]}/{doc[8..12]}-{doc[12..]}";
        Relatorio=item=="RelatorioVendas";
        if(item!=null && (!Relatorio || !a.Abc)){
            Response.StatusCode=403;
            Aviso="Seu usuário não tem acesso a essa opção.";
            return Page();
        }
        if(!Relatorio){
            if(!a.Painel) return Page();
            var anoBase=ano is >=2017 && ano<=Math.Max(Hoje.Year,2032)?ano.Value:Hoje.Year;
            Geral=await PainelGeral.Consultar(db,a,Hoje,anoBase,log,ct);
        }
        Empresas=await AbcVendas.Opcoes(db,a,"empresas","",ct);
        Secoes=await AbcVendas.Opcoes(db,a,"secoes","",ct);
        if(Empresas.Length==0 || Secoes.Length==0){
            if(!Relatorio)return Page();
            Aviso="Confira o cadastro de empresas e seções para consultar as vendas.";
            return Page();
        }
        if(Relatorio){
            Inicio=Fim=Data(Hoje);
            if(periodo=="semana"){Inicio=Data(Hoje.AddDays(-6));Detalhe="dia";}
            else if(DateTime.TryParseExact(dia,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var data))
                Inicio=Fim=Data(data);
        } else {
            try{
                Semana=await AbcVendas.Buscar(db,new Filtros{De=Hoje.AddDays(-6),Ate=Hoje,Detalhe="dia",
                Empresas=Empresas.Select(x=>x.Id).ToArray(),Secoes=Secoes.Select(x=>x.Id).ToArray()},a,ct);
            }catch(SqlException ex) when(!ct.IsCancellationRequested){
                log.LogWarning("Resumo semanal do ABC indisponível, SQL {Codigo}",ex.Number);
            }
        }
        return Page();
    },true);

    public Task<IActionResult> OnGetBuscaAsync(string tipo,string? termo)=>Ler(async(db,a,ct)=>{
        if(!a.Abc) return StatusCode(403);
        if(termo?.Length>80 || tipo is not ("clientes" or "produtos" or "familias" or "fornecedores")) return BadRequest();
        return new JsonResult(await AbcVendas.Opcoes(db,a,tipo,termo?.Trim()??"",ct));
    });

    public Task<IActionResult> OnPostDadosAsync([FromBody] Filtros? filtro,string? modo)=>Ler(async(db,a,ct)=>{
        if(!a.Abc) return StatusCode(403);
        if(!ModelState.IsValid || filtro==null) return BadRequest("Confira os filtros.");
        if(modo=="produto") return new JsonResult(await AbcVendas.Informacoes(db,a,filtro,ct));
        var resultado=await AbcVendas.Buscar(db,filtro,a,ct);
        if(modo=="excel")
            return File(PlanilhaAbc.Exportar(resultado,filtro),"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet","ABC-Vendas.xlsx");
        return new JsonResult(resultado);
    });
}
