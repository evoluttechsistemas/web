using Microsoft.AspNetCore.DataProtection;
using System.Data;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
var protecao=builder.Services.AddDataProtection();
if(builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Demonstracao"))
    protecao.UseEphemeralDataProtectionProvider();
builder.Services.AddSingleton<Central>();
builder.Services.AddHostedService<Campanhas>();
builder.Services.AddSingleton<Catalogo>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<Avisos>();
builder.Services.AddHostedService<MonitorOfertas>();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("fotos",ctx => RateLimitPartition.GetFixedWindowLimiter(
        ctx.Connection.RemoteIpAddress?.ToString() ?? "local",
        _ => new FixedWindowRateLimiterOptions { PermitLimit=180, Window=TimeSpan.FromMinutes(1), QueueLimit=0 }));
    o.AddPolicy("limite", ctx => RateLimitPartition.GetFixedWindowLimiter(
        (ctx.Connection.RemoteIpAddress, ctx.Request.Method),
        _ => new FixedWindowRateLimiterOptions {
            PermitLimit = HttpMethods.IsPost(ctx.Request.Method) ? 12 : 60,
            Window = TimeSpan.FromMinutes(1), QueueLimit = 0
        }));
});
var app = builder.Build();
var lojas = builder.Configuration.GetSection("Lojas").Get<Dictionary<string,Loja>>() ?? new();
bool demo = app.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("Demonstracao");
if (demo) lojas["demo"] = new("Mercado Primavera", "00000000000000", 1);
foreach (var (slug, loja) in lojas)
{
    if (!Regex.IsMatch(slug, "^[a-z0-9][a-z0-9-]{0,59}$") || slug == "api" ||
        string.IsNullOrWhiteSpace(loja.Nome) || !Regex.IsMatch(loja.Cnpj ?? "", @"\A[0-9]{14}\z") ||
        loja.CodEmp <= 0)
        throw new InvalidOperationException("Revise a configuração da loja " + slug);
}
if (!app.Environment.IsDevelopment()) { app.UseHsts(); app.UseHttpsRedirection(); }
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["Content-Security-Policy"] =
        "default-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; object-src 'none'; form-action 'self'";
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers.CacheControl = "no-store";
    try { await next(); }
    catch (Exception ex) when (!ctx.Response.HasStarted)
    {
        app.Logger.LogWarning("Falha no clube: {Tipo} {Numero}", ex.GetType().Name,(ex as SqlException)?.Number);
        ctx.Response.StatusCode = 503;
    }
});
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
var pagina=File.ReadAllText(Path.Combine(app.Environment.WebRootPath,"clube.html"));
app.MapGet("/",()=>Results.Content(pagina,"text/html"));
app.MapGet("/{slug}", (string slug) =>
{
    if(!Regex.IsMatch(slug,@"\A[a-z0-9][a-z0-9-]{0,59}\z")) return Results.NotFound();
    string links=$"""
        <link rel="manifest" href="/api/{slug}/manifest.webmanifest">
        <link rel="apple-touch-icon" sizes="180x180" href="/api/{slug}/icone/180.png">
        <meta name="apple-mobile-web-app-capable" content="yes">
        """;
    return Results.Content(pagina.Replace("</head>",links+"</head>"),"text/html");
});

async Task<Loja?> Localizar(string slug,Central central,CancellationToken ct)
{
    if (!Regex.IsMatch(slug,@"\A[a-z0-9][a-z0-9-]{0,59}\z")) return null;
    if (lojas.TryGetValue(slug,out var local)) return local;
    if (demo && string.IsNullOrWhiteSpace(builder.Configuration.GetConnectionString("Connection"))) return null;
    return await central.LojaHelp(slug,ct);
}
var avisos=app.Services.GetRequiredService<Avisos>();
avisos.Localizar=Localizar;
var api = app.MapGroup("/api/{slug}").RequireRateLimiting("limite");
api.MapGet("", async (string slug, HttpContext ctx, Central central, CancellationToken ct) =>
{
    var loja=await Localizar(slug,central,ct);
    if (loja is null) return Results.NotFound();
    var logado=SessaoClube.Ler(ctx,loja,slug)!=null;
    if (demo && slug=="demo") return Results.Ok(new { loja.Nome, demo=true, delivery=true,logado });
    await using var cmd=await loja.Comando(central,ct);
    await using var db=cmd.Connection!;
    cmd.CommandText = """
        SELECT CASE WHEN DATALENGTH(Logo) BETWEEN 1 AND 3145728 THEN CONVERT(varbinary(max),Logo) END, CorEscura, CorClara
        FROM dbo.Empresa WHERE Codigo=@emp AND ISNULL(Inativo,'N')='N' AND @@SERVICENAME=@instancia
        AND REPLACE(REPLACE(REPLACE(REPLACE(CNPJ,'.',''),'/',''),'-',''),' ','')=@cnpj
        """;
    cmd.CommandText+="; "+Delivery.Habilitado;
    bool campanhas=await Campanhas.Vigencia(cmd,ct);
    bool avisosPedido=await Delivery.AvisosDisponiveis(db,loja.CodEmp,ct);
    SqlDataReader leitor;
    try { leitor=await cmd.ExecuteReaderAsync(ct); }
    catch(SqlException ex) when (ex.Number==207)
    {
        cmd.CommandText=cmd.CommandText.Replace(", CorEscura, CorClara",", NULL, NULL");
        leitor=await cmd.ExecuteReaderAsync(ct);
    }
    await using var dados=leitor;
    if (!await dados.ReadAsync(ct)) return Results.StatusCode(503);
    var logo=Imagem(dados[0] as byte[]);
    var corEscura=Tema.Cor(dados[1].ToString());
    var corClara=Tema.Cor(dados[2].ToString());
    var delivery=await dados.NextResultAsync(ct) && await dados.ReadAsync(ct) && dados.GetInt32(0)==1;
    var somenteDelivery=delivery && dados.GetInt32(1)==0;
    return Results.Ok(new { loja.Nome,logo,corEscura,corClara,delivery,somenteDelivery,logado,campanhas,avisosPedido });
});
api.MapPost("/ativar", async (string slug, Cadastro cadastro, Central central, CancellationToken ct) =>
{
    var loja=await Localizar(slug,central,ct);
    if (loja is null) return Results.NotFound();
    if (!cadastro.Valido()) return Results.BadRequest();
    if (demo && slug=="demo") return Results.Ok(new { demo=true });
    await using var cmd=await loja.Comando(central,ct);
    await using var db=cmd.Connection!;
    bool somenteDelivery=await Delivery.SomenteDelivery(cmd,ct);
    cmd.CommandType=somenteDelivery?CommandType.Text:CommandType.StoredProcedure;
    cmd.CommandText=somenteDelivery?CadastroDelivery.Sql:"dbo.EvolutClubeAtivar";
    cmd.Parameters.Add("@nome",SqlDbType.NVarChar,60).Value=cadastro.Nome.Trim();
    string cpf=cadastro.Cpf, tel=cadastro.Celular;
    cmd.Parameters.Add("@cpf",SqlDbType.VarChar,14).Value=$"{cpf[..3]}.{cpf[3..6]}.{cpf[6..9]}-{cpf[9..]}";
    cmd.Parameters.Add("@celular",SqlDbType.VarChar,15).Value=$"({tel[..2]}) {tel[2..7]}-{tel[7..]}";
    await using var retorno=await cmd.ExecuteReaderAsync(ct);
    if (!await retorno.ReadAsync(ct)) return Results.StatusCode(503);
    var situacao=retorno.GetString(0);
    if(situacao=="REVISAR")return Results.Conflict();
    if(situacao!="ATIVO")return Results.StatusCode(503);
    bool jaAtivo=retorno.FieldCount>1 && retorno.GetBoolean(1);
    await retorno.DisposeAsync();

    // Reativar sem marcar a opção mantém a preferência anterior do cliente.
    bool? whatsAppAtivo=null;
    if(cadastro.ReceberWhatsApp && !somenteDelivery){
        try {
            cmd.CommandType=CommandType.Text;
            cmd.Parameters.RemoveAt("@nome");
            cmd.Parameters.RemoveAt("@cpf");
            cmd.Parameters.RemoveAt("@celular");
            cmd.CommandText="";
            if(await Campanhas.Vigencia(cmd,ct))
                whatsAppAtivo=await Campanhas.SalvarPreferencia(cmd,new Acesso(cpf,tel),true,ct);
        }
        catch(Exception ex) when(ex is SqlException or InvalidOperationException or TimeoutException){
            app.Logger.LogWarning("Cadastro ativo. Falha ao registrar preferência do WhatsApp: {Tipo} {Numero}",
                ex.GetType().Name,(ex as SqlException)?.Number);
        }
    }
    return Results.Ok(new { ativo=true,jaAtivo,whatsAppAtivo });
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4096));
api.MapGet("/ofertas", async (string slug, Catalogo catalogo, Central central, CancellationToken ct) =>
{
    var loja=await Localizar(slug,central,ct);
    if (loja is null) return Results.NotFound();
    if (demo && slug=="demo") return Results.Ok(Catalogo.Exemplo);
    return Results.Ok(await catalogo.Listar(loja, central, ct));
});
api.MapGet("/preferencia-whatsapp",async (string slug,HttpContext ctx,Central central,CancellationToken ct)=>{
    var loja=await Localizar(slug,central,ct);
    if(loja==null||demo&&slug=="demo")return Results.NotFound();
    var acesso=SessaoClube.Ler(ctx,loja,slug);
    if(acesso==null)return Results.Unauthorized();
    return await Campanhas.Preferencia(loja,central,acesso,null,ct);
});
api.MapPost("/preferencia-whatsapp",async (string slug,HttpContext ctx,Central central,PreferenciaClube escolha,CancellationToken ct)=>{
    var loja=await Localizar(slug,central,ct);
    if(loja==null||demo&&slug=="demo")return Results.NotFound();
    var acesso=SessaoClube.Ler(ctx,loja,slug);
    if(acesso==null)return Results.Unauthorized();
    return await Campanhas.Preferencia(loja,central,acesso,escolha.Aceite,ct);
});
api.MapPost("/entrar",async (string slug,HttpContext ctx,Acesso acesso,Central central,CancellationToken ct)=>{
    var loja=await Localizar(slug,central,ct);
    if(loja==null) return Results.NotFound();
    return await SessaoClube.Entrar(ctx,loja,slug,acesso,central,demo && slug=="demo",ct);
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(1024));
api.MapPost("/sair",(string slug,HttpContext ctx)=>{
    ctx.Response.Cookies.Delete("clube-"+slug,new CookieOptions{Path="/api/"+slug});
    return Results.NoContent();
});
api.MapGet("/delivery",async (string slug,HttpContext ctx,string? busca,int? depois,Central central,CancellationToken ct)=>{
    var loja=await Localizar(slug,central,ct);
    if(loja==null) return Results.NotFound();
    var logado=SessaoClube.Ler(ctx,loja,slug)!=null;
    if(demo && slug=="demo") return Results.Ok(new {logado,taxa=5,mais=false,itens=Catalogo.Exemplo
        .Where(p=>p.Nome.Contains(busca??"",StringComparison.OrdinalIgnoreCase))
        .Select(p=>new {p.Codigo,p.Nome,p.Unidade,p.Normal,preco=p.Clube,fracao=p.Unidade=="KG",estoque=20})});
    return await Delivery.Listar(loja,central,busca,depois??0,logado,ct);
});
api.MapPost("/conferir",async (string slug,HttpContext ctx,int[] codigos,Central central,CancellationToken ct)=>{
    var loja=await Localizar(slug,central,ct);
    if(loja==null) return Results.NotFound();
    var acesso=SessaoClube.Ler(ctx,loja,slug);
    if(acesso==null) return Results.Unauthorized();
    if(demo && slug=="demo") return Results.NoContent();
    return await Delivery.Listar(loja,central,null,0,true,ct,codigos,acesso);
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(2048));
api.MapPost("/delivery",async (string slug,HttpContext ctx,Compra pedido,Central central,CancellationToken ct)=>{
    var loja=await Localizar(slug,central,ct);
    if(loja==null) return Results.NotFound();
    var acesso=SessaoClube.Ler(ctx,loja,slug);
    if(acesso==null) return Results.Unauthorized();
    if(demo && slug=="demo") return Results.Ok(new {numero="DEMO",situacao="P",pedido.Total});
    return await Delivery.Enviar(loja,central,pedido,acesso,ct);
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(32768));
api.MapGet("/pedidos",async (string slug,HttpContext ctx,int? antes,Central central,CancellationToken ct)=>{
    var loja=await Localizar(slug,central,ct);
    if(loja==null) return Results.NotFound();
    var acesso=SessaoClube.Ler(ctx,loja,slug);
    if(acesso==null) return Results.Unauthorized();
    if(demo && slug=="demo") return Results.Ok(new {pedidos=Array.Empty<object>(),antes=0});
    return await Delivery.Pedidos(loja,central,acesso,antes??0,ct);
});
app.MapGet("/api/{slug}/foto/{id:int}", async (string slug,int id,bool? delivery,Central central,CancellationToken ct) =>
{
    if (id<=0 || (demo && slug=="demo")) return Results.NotFound();
    var loja=await Localizar(slug,central,ct);
    if (loja is null) return Results.NotFound();
    await using var cmd=await loja.Comando(central,ct);
    await using var db=cmd.Connection!;
    cmd.CommandText=delivery==true?Delivery.Foto:"SELECT p.Imagem " + Catalogo.Filtro +
        " AND p.Codigo=@id AND DATALENGTH(p.Imagem) BETWEEN 1 AND 3145728";
    cmd.Parameters.Add("@id",SqlDbType.Int).Value=id;
    await Campanhas.Vigencia(cmd,ct,delivery!=true);
    var dados=await cmd.ExecuteScalarAsync(ct) as byte[];
    var tipo=TipoImagem(dados);
    return tipo is null ? Results.NotFound() : Results.File(dados!,"image/"+tipo);
}).RequireRateLimiting("fotos");
api.MapGet("/manifest.webmanifest",async (string slug,Central central,CancellationToken ct)=>{
    var loja=await Localizar(slug,central,ct);
    return loja==null ? Results.NotFound() : Instalacao.Manifesto(slug,loja);
});
api.MapGet("/icone/{tamanho:int}.png",async (string slug,int tamanho,Central central,
    Microsoft.Extensions.Caching.Memory.IMemoryCache cache,CancellationToken ct)=>{
    if(tamanho is not (180 or 192 or 512)) return Results.NotFound();
    var loja=await Localizar(slug,central,ct);
    if(loja==null) return Results.NotFound();
    return Results.File(await Instalacao.Icone(loja,central,tamanho,cache,demo && slug=="demo",ct),"image/png");
});
api.MapGet("/avisos",async (string slug,Central central,CancellationToken ct)=>{
    if(slug=="demo" || await Localizar(slug,central,ct)==null) return Results.NotFound();
    return Results.Ok(new { chave=avisos.Chaves.Publica });
});
api.MapPost("/avisos", async (string slug, PedidoAviso pedido, Central central, Catalogo catalogo,CancellationToken ct)=>{
    if(!pedido.Valido()) return Results.BadRequest();
    var loja=await Localizar(slug,central,ct);
    if(loja==null || slug=="demo") return Results.NotFound();
    var ofertas=pedido.Acao=="ativar" ? await catalogo.Listar(loja,central,ct) : null;
    return Results.Ok(new { ativo=avisos.Inscricao(slug,loja,pedido,ofertas) });
}).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(8192));
app.Run();

static string? Imagem(byte[]? b) => TipoImagem(b) is string tipo
    ? $"data:image/{tipo};base64,{Convert.ToBase64String(b!)}" : null;
static string? TipoImagem(byte[]? b)
{
    if (b is not {Length: >= 8}) return null;
    string? tipo=b switch {
        [137,80,78,71,13,10,26,10,..]=>"png", [255,216,255,..]=>"jpeg",
        [71,73,70,56,..]=>"gif", [66,77,..]=>"bmp",
        [82,73,70,70,_,_,_,_,87,69,66,80,..]=>"webp", _=>null
    };
    return tipo;
}

record Loja(string Nome,string Cnpj,int CodEmp)
{
    internal async Task<SqlCommand> Comando(Central central,CancellationToken ct)
    {
        var (db,instancia)=await central.Conectar(Cnpj,ct);
        
        try {
            await db.OpenAsync(ct);
            var cmd=db.CreateCommand();
            cmd.CommandTimeout=10;
            cmd.Parameters.Add("@emp",SqlDbType.Int).Value=CodEmp;
            cmd.Parameters.Add("@cnpj",SqlDbType.VarChar,14).Value=Cnpj;
            cmd.Parameters.Add("@instancia",SqlDbType.NVarChar,128).Value=instancia;
            return cmd;
        } catch { await db.DisposeAsync(); throw; }
    }
}

record Cadastro(string Nome,string Cpf,string Celular,bool Aceite,bool ReceberWhatsApp=false)
{
    public bool Valido()
    {
        if (!Aceite || Nome is not { Length: >=3 and <=60 } ||
            !Regex.IsMatch(Nome.Trim(),@"\A\p{L}[\p{L} '’.-]* \p{L}[\p{L} '’.-]*\z") ||
            !Regex.IsMatch(Celular??"", @"\A[1-9][0-9]9[0-9]{8}\z") ||
            Cpf is not {Length:11} || !Cpf.All(char.IsAsciiDigit) || Cpf.Distinct().Count()==1) return false;
        for (int n=9;n<=10;n++) {
            int soma=0;
            for (int i=0;i<n;i++) soma+=(Cpf[i]-'0')*(n+1-i);
            if ((soma*10%11)%10 != Cpf[n]-'0') return false;
        }
        return true;
    }
}
