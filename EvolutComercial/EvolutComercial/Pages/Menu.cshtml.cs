using EvolutComercial.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EvolutComercial.Pages;

[Authorize, ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class MenuModel(UsuarioService usuarios) : PageModel
{
    public GrupoMenu[] Grupos {get; private set;}=[];
    public Opcao[] Atalhos {get; private set;}=[];
    public Opcao? Atual {get; private set;}
    public string? Aviso {get; private set;}
    public string Documento {get; private set;}="";
    public async Task<IActionResult> OnGetAsync(string? item)
    {
        try
        {
            var lista=await usuarios.CarregarMenu(User,HttpContext.RequestAborted);
            if(lista==null)
            {
                await HttpContext.SignOutAsync();
                return RedirectToPage("/Index");
            }
            Grupos=lista;
        }
        catch(LoginIndisponivel)
        {
            Response.StatusCode=503;
            Aviso="Não foi possível consultar suas permissões. Tente novamente.";
            return Page();
        }
        var c=User.FindFirst("CNPJ")!.Value;
        Documento=$"{c[..2]}.{c[2..5]}.{c[5..8]}/{c[8..12]}-{c[12..]}";
        var todos=Grupos.SelectMany(g=>g.Itens).ToArray();
        if(item!=null)
        {
            Atual=todos.SingleOrDefault(x=>x.Chave==item);
            if(Atual==null)
            {
                Response.StatusCode=403;
                Aviso="Essa opção não está disponível para o seu usuário.";
            }
        }
        string[] prioridade=["PDV","cliente","Produtos","Vendas","Orcamento","ConsultaEstoque","ContaReceber","ContaPagar"];
        Atalhos=prioridade.Select(k=>todos.FirstOrDefault(x=>x.Chave==k)).OfType<Opcao>().Take(4).ToArray();
        return Page();
    }
}