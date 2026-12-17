using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

var b=WebApplication.CreateBuilder(args);
var keys=b.Services.AddDataProtection().SetApplicationName("EvolutPonto.v1");
if(OperatingSystem.IsWindows())
    keys.PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(b.Environment.ContentRootPath,"App_Data","Chaves"))).ProtectKeysWithDpapi(true);
b.Services.AddScoped<Ponto>();
b.Services.AddRateLimiter(o=>{
    o.RejectionStatusCode=429;
    o.AddPolicy("limite",ctx=>RateLimitPartition.GetFixedWindowLimiter(
        (ctx.Connection.RemoteIpAddress,ctx.Request.Path.Value?.ToLowerInvariant()),k=>new FixedWindowRateLimiterOptions{
            PermitLimit=k.Item2 is "/api/login" or "/api/admin"?12:100,Window=TimeSpan.FromMinutes(1),QueueLimit=0
        }));
});
var app=b.Build();
if(!app.Environment.IsDevelopment()){app.UseHsts();app.UseHttpsRedirection();}
app.Use(async(ctx,next)=>{
    var r=ctx.Response.Headers;
    r.CacheControl="no-store";
    r["X-Content-Type-Options"]="nosniff";
    r["Content-Security-Policy"]="default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";
    if(!Dispositivo.Computador(ctx.Request.Headers.UserAgent.ToString(),ctx.Request.Headers["Sec-CH-UA-Mobile"].ToString(),ctx.Request.Headers["Sec-CH-UA-Platform"].ToString())){
        ctx.Response.StatusCode=403;ctx.Response.ContentType="text/plain; charset=utf-8";
        await ctx.Response.WriteAsync("EvolutPonto • Acesso disponível exclusivamente em computadores.");return;
    }
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRateLimiter();
app.MapPost("/api/{acao}",async (HttpContext ctx,string acao,Ponto ponto,ILogger<Program> log)=>{
    if(ctx.Request.Headers["X-Ponto"]!="1"||!ctx.Request.HasJsonContentType()||
       (ctx.Request.Headers.TryGetValue("Origin",out var origin)&&origin!=$"{ctx.Request.Scheme}://{ctx.Request.Host}"))
        return Results.StatusCode(403);
    if(ctx.Request.ContentLength is null or >32768)return Results.StatusCode(413);
    try{
        var pedido=await ctx.Request.ReadFromJsonAsync<Pedido>()??throw new Aviso("Pedido inválido.");
        return await ponto.Executar(ctx,acao,pedido);
    }catch(Aviso ex){return Results.Json(new{erro=ex.Message},statusCode:ex.Status);}
    catch(System.Text.Json.JsonException){return Results.BadRequest(new{erro="Revise os campos."});}
    catch(Exception ex){
        var erros=(ex as SqlException)?.Errors.Cast<SqlError>().ToArray()??[];
        var erro=erros.FirstOrDefault(e=>e.Number==5120)??erros.FirstOrDefault();
        var os=erro?.Number==5120?Ponto.CodigoWindows(erro.Message):null;
        log.LogError("Ponto {Acao} | {Tipo} | SQL {Numero} | {Id} | Etapa {Etapa} | Windows {Windows} | Linha {Linha}",acao,ex.GetType().Name,erro?.Number,ctx.TraceIdentifier,ponto.Etapa,os,erro?.LineNumber);
        return Results.Json(new{erro=Ponto.Diagnostico(ponto.Etapa,erro?.Number,os)+" Referência "+ctx.TraceIdentifier},statusCode:503);
    }
}).RequireRateLimiting("limite");
app.Run();

static class Dispositivo {
    public static bool Computador(string ua,string mobile,string plataforma) =>
        mobile!="?1" && !Regex.IsMatch(ua+" "+plataforma,"Android|iPhone|iPad|iPod|Mobile|Tablet|Silk/|IEMobile|Windows Phone|iOS",RegexOptions.IgnoreCase)
        && Regex.IsMatch(ua,@"Windows NT|Macintosh|X11|CrOS",RegexOptions.IgnoreCase);
}
sealed class Aviso(string mensagem,int status=400):Exception(mensagem){public int Status=>status;}
sealed class Pedido {
    public string Cnpj{get;set;}="";
    public string Usuario{get;set;}="";
    public string Senha{get;set;}="";
    public string Terminal{get;set;}="";
    public bool Lembrar{get;set;}
    public bool Preparar{get;set;}
    public string Cracha{get;set;}="";
    public Guid Evento{get;set;}
    public int Codigo{get;set;}
    public DateTime Inicio{get;set;}
    public DateTime Fim{get;set;}
    public string[] Horas{get;set;}=[];
    public string Motivo{get;set;}="";
    public string Tipo{get;set;}="";
    public string Versao{get;set;}="";
    public Pessoa Pessoa{get;set;}=new();
}

