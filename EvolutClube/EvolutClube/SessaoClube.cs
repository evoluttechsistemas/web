using Microsoft.AspNetCore.DataProtection;
using System.Text.Json;

internal record Acesso(string Cpf,string Celular)
{
    internal bool Valido()=>new Cadastro("Cliente Clube",Cpf,Celular,true).Valido();
}

internal static class SessaoClube
{
    static ITimeLimitedDataProtector Protetor(HttpContext ctx,Loja loja,string slug)=>
        ctx.RequestServices.GetRequiredService<IDataProtectionProvider>()
        .CreateProtector("EvolutClube.Pedido",slug,loja.Cnpj,loja.CodEmp.ToString()).ToTimeLimitedDataProtector();

    internal static Acesso? Ler(HttpContext ctx,Loja loja,string slug){
        if(!ctx.Request.Cookies.TryGetValue("clube-"+slug,out var valor)) return null;
        try {return JsonSerializer.Deserialize<Acesso>(Protetor(ctx,loja,slug).Unprotect(valor));}
        catch(System.Security.Cryptography.CryptographicException){return null;}
    }

    internal static async Task<IResult> Entrar(HttpContext ctx,Loja loja,string slug,Acesso dados,
        Central central,bool simulado,CancellationToken ct){
        if(!dados.Valido()) return Results.Unauthorized();
        if(!simulado){
            await using var cmd=await loja.Comando(central,ct);
            await using var db=cmd.Connection!;
            cmd.CommandText=await Delivery.Adaptar(cmd,"SELECT COUNT(*) "+Delivery.Membro,ct);
            cmd.Parameters.AddWithValue("@cpf",dados.Cpf);
            cmd.Parameters.AddWithValue("@tel",dados.Celular);
            if(Convert.ToInt32(await cmd.ExecuteScalarAsync(ct))!=1) return Results.Unauthorized();
        }
        var prazo=TimeSpan.FromHours(8);
        var valor=Protetor(ctx,loja,slug).Protect(JsonSerializer.Serialize(dados),prazo);
        ctx.Response.Cookies.Append("clube-"+slug,valor,new CookieOptions{
            HttpOnly=true,Secure=ctx.Request.IsHttps,SameSite=SameSiteMode.Strict,MaxAge=prazo,Path="/api/"+slug});
        return Results.NoContent();
    }
}

