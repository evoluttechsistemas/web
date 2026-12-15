using EvolutComercial.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.SqlClient;

namespace EvolutComercial.Pages;

[Authorize,ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class VendaAfvModel(UsuarioService usuarios,ILogger<VendaAfvModel> log):PageModel
{
    public int Vendedor {get;private set;}
    public int Empresa {get;private set;}
    public string? Erro {get;private set;}
    public Guid Chave {get;}=Guid.NewGuid();

    async Task<IActionResult> Executar(Func<SqlConnection,Acesso,CancellationToken,Task<IActionResult>> fn,bool tela=false)
    {
        var ct=HttpContext.RequestAborted;
        try{
            return await usuarios.ComLoja<IActionResult>(User,ct,(db,a)=>{
                if(!a.Afv)throw new UnauthorizedAccessException();
                return fn(db,a,ct);
            });
        }
        catch(SessaoInvalida){
            await HttpContext.SignOutAsync();
            return tela?RedirectToPage("/Index"):Unauthorized();
        }
        catch(UnauthorizedAccessException){
            if(!tela)return StatusCode(403);
            Response.StatusCode=403;Erro="Seu usuário não tem permissão de Integração de Vendas.";return Page();
        }
        catch(FiltroInvalido e){return BadRequest(e.Message);}
        catch(Exception e) when(!ct.IsCancellationRequested){
            log.LogWarning("Venda AFV indisponível. Tipo {Tipo}, SQL {Numero}",e.GetType().Name,(e as SqlException)?.Number);
            if(!tela)return StatusCode(503);
            Response.StatusCode=503;Erro="Não foi possível consultar a loja. Tente novamente.";return Page();
        }
    }
    public Task<IActionResult> OnGetAsync()=>Executar((db,a,ct)=>{
        Vendedor=a.Vendedor;Empresa=a.Empresa;
        return Task.FromResult<IActionResult>(Page());
    },true);
    public Task<IActionResult> OnPostBuscaAsync(string lista,string? q)=>Executar(async(db,a,ct)=>
        new JsonResult(await VendaExterna.Ler(db,a,lista,q,ct)));
    public Task<IActionResult> OnGetFotoAsync(int codigo)=>Executar(async(db,a,ct)=>{
        using var cmd=new SqlCommand(SqlAfv.Foto,db);
        cmd.Parameters.Add("@emp",System.Data.SqlDbType.Int).Value=a.Empresa;
        cmd.Parameters.Add("@id",System.Data.SqlDbType.Int).Value=codigo;
        if(await cmd.ExecuteScalarAsync(ct) is not byte[] bytes || bytes.Length<8)return NotFound();
        string? tipo=bytes switch{
            [255,216,255,..]=>"image/jpeg",[137,80,78,71,..]=>"image/png",[71,73,70,..]=>"image/gif",
            [66,77,..]=>"image/bmp",[82,73,70,70,_,_,_,_,87,69,66,80,..]=>"image/webp",_=>null};
        return tipo==null?NotFound():File(bytes,tipo);
    });
    public Task<IActionResult> OnPostConfirmarAsync([FromBody]PedidoAfv? pedido)=>Executar(async(db,a,ct)=>{
        if(!ModelState.IsValid||pedido==null)return BadRequest("Confira os campos do pedido.");
        return new JsonResult(await VendaExterna.Gravar(db,a,pedido,ct));
    });
}
