using EvolutComercial.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;
using System.Globalization;

namespace EvolutComercial.Pages;

[Authorize,ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class EstoqueModel(UsuarioService usuarios,ILogger<EstoqueModel> log):PageModel {
    public bool Dia=>RouteData.Values["modo"]?.ToString()=="dia";
    public Acesso? Direitos{get;private set;}
    public string? Aviso{get;private set;}
    public string Empresa{get;private set;}="";
    public string Titulo=>Dia?"Estoque de um dia específico":"Consultar Estoque";
    [BindProperty] public string Inicio{get;set;}="";
    [BindProperty] public string Fim{get;set;}="";
    [BindProperty] public string Situacao{get;set;}="T";
    [BindProperty] public int Codigo{get;set;}
    [BindProperty] public string? Produto{get;set;}
    public string Estado=>Situacao switch{"S"=>"Ativos","N"=>"Inativos",_=>"Todos"};
    public int Pagina{get;private set;}=1;
    public ExtratoEstoque? Extrato{get;private set;}
    public InventarioDia? Posicao{get;private set;}
    public int Registros=>Posicao?.Registros??Extrato?.Registros??0;
    public int Paginas=>(int)Math.Ceiling(Registros/(double)EstoqueLoja.Tamanho);
    public DateTime DataFinal{get;private set;}
    public string Periodo{get;private set;}="";
    public static bool Permitido(string? modo,Acesso a)=>modo switch{
        "consulta"=>a.ConsultaEstoque,"dia"=>a.RelatorioEstoque,_=>false
    };
    private async Task<IActionResult> Ler(Func<SqlConnection,Acesso,CancellationToken,Task<IActionResult>> acao,bool busca=false){
        var ct=HttpContext.RequestAborted;
        try{
            return await usuarios.ComLoja<IActionResult>(User,ct,async(db,a)=>{
                if(!Permitido(RouteData.Values["modo"]?.ToString(),a))return StatusCode(403);
                Direitos=a;
                return await acao(db,a,ct);
            });
        }catch(SessaoInvalida){
            await HttpContext.SignOutAsync();
            if(busca)return Unauthorized();
            return RedirectToPage("/Index");
        }catch(UnauthorizedAccessException){return StatusCode(403);}
        catch(Exception ex) when(!ct.IsCancellationRequested){
            log.LogWarning("Estoque {Tipo} SQL {Numero} | {Ref}",ex.GetType().Name,(ex as SqlException)?.Number,HttpContext.TraceIdentifier);
            Response.StatusCode=503;
            if(busca)return StatusCode(503);
            Aviso="Não foi possível consultar o estoque da empresa. Tente novamente. Referência "+HttpContext.TraceIdentifier;
            return Page();
        }
    }
    public Task<IActionResult> OnGetAsync()=>Ler(async(db,a,ct)=>{
        using var cmd=new SqlCommand("SELECT GETDATE()",db);
        Inicio=Fim=MenuModel.Data((DateTime)(await cmd.ExecuteScalarAsync(ct))!);
        return Page();
    });
    public Task<IActionResult> OnPostProdutosAsync(string? termo)=>Ler(async(db,a,ct)=>{
        if(Dia)return StatusCode(403);
        termo=termo?.Trim();
        if(string.IsNullOrEmpty(termo)||termo.Length>120)return BadRequest();
        return new JsonResult(await EstoqueLoja.Buscar(db,a,termo,ct));
    },true);

    static bool Data(string? valor,out DateTime data)=>DateTime.TryParseExact(valor,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out data)&&data.Year is >=1753 and <9999;
    IActionResult Falha(string texto){Aviso=texto;return Page();}
    public Task<IActionResult> OnPostAsync(int pagina=1,string? formato=null)=>Ler(async(db,a,ct)=>{
        if(pagina<1||pagina>int.MaxValue/EstoqueLoja.Tamanho)return BadRequest();
        Pagina=pagina;
        if(!Data(Fim,out var fim))return Falha("Confira a data informada.");
        DataFinal=fim;
        if(!Dia){
            if(formato!=null)return StatusCode(403);
            if(!Data(Inicio,out var inicio)||inicio>fim)return Falha("A data inicial deve ser anterior ou igual à data final.");
            if(Codigo<=0)return Falha("Selecione o produto para consultar o estoque.");
            Extrato=await EstoqueLoja.Consultar(db,a,Codigo,inicio,fim,pagina,ct);
            if(Extrato==null)return Falha("Produto indisponível para esta empresa.");
            Produto=Extrato.Produto;
            Periodo=$"{inicio:dd/MM/yyyy} a {fim:dd/MM/yyyy}";
        }else{
            if(Situacao is not ("S" or "N" or "T"))return Falha("Selecione a situação dos produtos.");
            if(formato is not (null or "pdf" or "imprimir"))return BadRequest();
            using var cmd=new SqlCommand("SELECT Razao FROM dbo.Empresa WHERE Codigo=@emp",db);
            cmd.Parameters.Add("@emp",System.Data.SqlDbType.Int).Value=a.Empresa;
            Empresa=(await cmd.ExecuteScalarAsync(ct))?.ToString()??"";
            Posicao=await EstoqueLoja.Relatorio(db,a,fim,Situacao,pagina,formato!=null,ct);
            if(formato!=null && Posicao.Registros>0){
                var pdf=EstoquePdf.Gerar(Posicao,Empresa,fim,Estado,ct);
                if(formato=="imprimir")return File(pdf,"application/pdf");
                return File(pdf,"application/pdf",$"Estoque-{fim:yyyyMMdd}.pdf");
            }
        }
        if(Pagina>Math.Max(1,Paginas))return Falha("O resultado mudou. Faça uma nova consulta.");
        return Page();
    });
}
