using System.Security.Claims;
using EvolutComercial.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EvolutComercial.Pages;

[ResponseCache(NoStore=true, Location=ResponseCacheLocation.None)]
[RequestSizeLimit(8192)]
public sealed class IndexModel(UsuarioService usuarios, LimiteLogin limite) : PageModel
{
    [BindProperty] public string Cnpj { get; set; } = "";
    [BindProperty] public string Usuario { get; set; } = "";
    [BindProperty] public bool Lembrar { get; set; }
    public const int DiasLembrar = 30;
    public string? Erro { get; private set; }
    public bool Autenticado => User.Identity?.IsAuthenticated == true;

    public IActionResult OnGet() => Autenticado ? RedirectToPage("/Menu") : Page();

    public async Task<IActionResult> OnPostAsync(string? senha)
    {
        if (Autenticado) return RedirectToPage("/Menu");
        if (UsuarioService.Documento(Cnpj)==null || string.IsNullOrWhiteSpace(Usuario)
            || Usuario.Length>150 || string.IsNullOrWhiteSpace(senha) || senha.Length>256)
        {
            Erro="Informe o CNPJ com 14 dígitos, o usuário e a senha.";
            return Page();
        }
        if (!limite.Aceitar(Cnpj,Usuario))
        {
            Erro="Muitas tentativas. Aguarde um minuto e tente novamente.";
            Response.StatusCode=429;
            return Page();
        }
        try
        {
            var pessoa=await usuarios.Autenticar(Cnpj,Usuario,senha);
            if (pessoa==null)
            {
                Erro="Confira o CNPJ, o usuário e a senha ou solicite a liberação do acesso.";
                return Page();
            }
            var identidade=new ClaimsIdentity(new[]{
                new Claim(ClaimTypes.NameIdentifier,pessoa.Codigo.ToString()),
                new Claim(ClaimTypes.Name,pessoa.Usuario),
                new Claim("CNPJ",pessoa.CNPJ), new Claim("Vinculo",pessoa.Vinculo),
                new Claim("Vendedor",pessoa.CodVendedor.ToString())
            },CookieAuthenticationDefaults.AuthenticationScheme);
            var sessao = new AuthenticationProperties { IsPersistent = Lembrar };
            if (Lembrar)
                sessao.ExpiresUtc = DateTimeOffset.UtcNow.AddDays(DiasLembrar);
            await HttpContext.SignInAsync(new ClaimsPrincipal(identidade), sessao);
            return RedirectToPage("/Menu");
        }
        catch(LoginIndisponivel)
        {
            Erro="Não foi possível consultar o servidor da empresa. Tente novamente ou contate o suporte.";
            return Page();
        }
    }

    public async Task<IActionResult> OnPostSairAsync()
    {
        await HttpContext.SignOutAsync();
        return RedirectToPage();
    }
}
