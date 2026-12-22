using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;

internal record PedidoAviso(string Acao, string Endpoint, string P256dh, string Auth)
{
    public bool Valido()
    {
        if(Acao is not ("ativar" or "desativar" or "consultar") ||
           Endpoint is not {Length: > 20 and <= 2048} || P256dh is not {Length:87} || Auth is not {Length:22} ||
           !Uri.TryCreate(Endpoint,UriKind.Absolute,out var uri) || uri.Scheme!="https" ||
           !uri.IsDefaultPort || uri.UserInfo!="" || uri.Fragment!="" || uri.AbsolutePath=="/") return false;
        string nome=uri.IdnHost.ToLowerInvariant();
        if(nome is not ("fcm.googleapis.com" or "web.push.apple.com" or "updates.push.services.mozilla.com")
            && !nome.EndsWith(".push.apple.com",StringComparison.Ordinal)
            && !nome.EndsWith(".notify.windows.com",StringComparison.Ordinal)) return false;
        try
        {
            byte[] ponto=WebEncoders.Base64UrlDecode(P256dh);
            if(ponto.Length!=65 || ponto[0]!=4 || WebEncoders.Base64UrlDecode(Auth).Length!=16) return false;
            using var chave=ECDiffieHellman.Create(new ECParameters {
                Curve=ECCurve.NamedCurves.nistP256,Q=new ECPoint{X=ponto[1..33],Y=ponto[33..]}});
            return true;
        }
        catch(Exception ex) when(ex is FormatException or CryptographicException or ArgumentException){ return false; }
    }
}

internal record ChavesPush(string Publica,string Privada);
internal record Dispositivo(string Endpoint,string P256dh,string Auth,Guid? Pendente=null);
internal class EstadoLoja
{
    public string Cnpj {get;set;}="";
    public int Empresa {get;set;}
    public Dictionary<int,decimal> Precos {get;set;}=new();
    public List<Dispositivo> Inscritos {get;set;}=new();
    public DateTime EnviarAte {get;set;}
    public string Texto {get;set;}="";
    public bool Mesma(Loja loja)=>Cnpj==loja.Cnpj && Empresa==loja.CodEmp;
    public static Dictionary<int,decimal> Mapa(IEnumerable<Oferta> lista)=>
        lista.GroupBy(x=>x.Codigo).ToDictionary(g=>g.Key,g=>g.Min(x=>x.Clube));

    public bool Comparar(IEnumerable<Oferta> lista)
    {
        var atual=Mapa(lista);
        if(atual.Count==Precos.Count && atual.All(x=>Precos.TryGetValue(x.Key,out var p) && p==x.Value)) return false;
        int novas=atual.Count(x=>!Precos.TryGetValue(x.Key,out var p) || x.Value<p);
        Precos=atual;
        if(novas>0)
        {
            Texto=novas==1?"Uma nova oferta no clube. Toque para conferir.":$"{novas} novas ofertas no clube. Toque para conferir.";
            EnviarAte=DateTime.UtcNow.AddHours(1);
            Guid lote=Guid.NewGuid();
            for(int i=0;i<Inscritos.Count;i++) Inscritos[i]=Inscritos[i] with {Pendente=lote};
        }
        else if(atual.Count==0) EnviarAte=DateTime.MinValue;
        return true;
    }
}

// Arquivos protegidos pelo Windows, fora da publicação. Uma instância do IIS por pasta.
internal sealed class Avisos(IConfiguration config,IWebHostEnvironment ambiente)
{
    public Func<string,Central,CancellationToken,Task<Loja?>> Localizar {get;set;}=null!;
    private readonly object trava=new();
    private ChavesPush? chaves;
    private string Pasta
    {
        get
        {
            string pasta=Path.GetFullPath(config["Avisos:Pasta"] ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),"EvolutTech","EvolutClube","Avisos"));
            if(pasta.StartsWith(ambiente.WebRootPath,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Pasta de avisos pública.");
            return pasta;
        }
    }
    private string Arquivo(string slug)
    {
        if(!System.Text.RegularExpressions.Regex.IsMatch(slug,@"\A[a-z0-9][a-z0-9-]{0,59}\z"))
            throw new InvalidOperationException();
        return Path.Combine(Pasta,"loja-"+slug+".dat");
    }
    private T Ler<T>(string arquivo)
    {
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        byte[] bytes=ProtectedData.Unprotect(File.ReadAllBytes(arquivo),null,DataProtectionScope.LocalMachine);
        try { return JsonSerializer.Deserialize<T>(bytes)??throw new InvalidDataException(); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    private void Gravar<T>(string arquivo,T dados)
    {
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(dados);
        try {
            File.WriteAllBytes(arquivo+".tmp",ProtectedData.Protect(bytes,null,DataProtectionScope.LocalMachine));
            File.Move(arquivo+".tmp",arquivo,true);
        } finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    public ChavesPush Chaves
    {
        get
        {
            lock(trava)
            {
                if(chaves!=null) return chaves;
                Directory.CreateDirectory(Pasta);
                string caminho=Path.Combine(Pasta,"vapid.dat");
                if(File.Exists(caminho)) return chaves=Ler<ChavesPush>(caminho);
                if(Links().Length!=0) throw new InvalidDataException("Restaure a chave dos avisos.");
                using var ec=ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var k=ec.ExportParameters(true);
                byte[] publica=[4,..k.Q.X!,..k.Q.Y!];
                var novas=new ChavesPush(WebEncoders.Base64UrlEncode(publica),WebEncoders.Base64UrlEncode(k.D!));
                Gravar(caminho,novas);
                return chaves=novas;
            }
        }
    }
    public string[] Links()=>!Directory.Exists(Pasta)?[]:Directory.GetFiles(Pasta,"loja-*.dat")
        .Select(x=>Path.GetFileNameWithoutExtension(x)[5..]).ToArray();

    public bool Inscricao(string slug,Loja loja,PedidoAviso pedido,List<Oferta>? ofertas)
    {
        lock(trava)
        {
            var arquivo=Arquivo(slug);
            EstadoLoja? estado=File.Exists(arquivo)?Ler<EstadoLoja>(arquivo):null;
            if(estado==null || !estado.Mesma(loja))
            {
                if(ofertas==null) return false;
                _=Chaves;
                estado=new EstadoLoja{Cnpj=loja.Cnpj,Empresa=loja.CodEmp,Precos=EstadoLoja.Mapa(ofertas)};
            }
            int pos=estado.Inscritos.FindIndex(x=>x.Endpoint==pedido.Endpoint);
            if(pos>=0)
            {
                var d=estado.Inscritos[pos];
                if(d.Auth!=pedido.Auth || d.P256dh!=pedido.P256dh) return false;
                if(pedido.Acao!="desativar") return true;
                estado.Inscritos.RemoveAt(pos);
                if(estado.Inscritos.Count==0) File.Delete(arquivo);
                else Gravar(arquivo,estado);
                return false;
            }
            if(pedido.Acao!="ativar") return false;
            if(ofertas==null) return false;
            estado.Comparar(ofertas);
            estado.Inscritos.Add(new(pedido.Endpoint,pedido.P256dh,pedido.Auth));
            Gravar(arquivo,estado);
            return true;
        }
    }

    public (string Texto,List<Dispositivo> Alvos) Preparar(string slug,Loja loja,List<Oferta> ofertas)
    {
        lock(trava)
        {
            string arquivo=Arquivo(slug);
            if(!File.Exists(arquivo)) return ("",[]);
            var estado=Ler<EstadoLoja>(arquivo);
            if(!estado.Mesma(loja)) return ("",[]);
            if(estado.Comparar(ofertas)) Gravar(arquivo,estado);
            return (estado.Texto,estado.Inscritos.Where(x=>x.Pendente!=null && estado.EnviarAte>DateTime.UtcNow).ToList());
        }
    }
    public void Concluir(string slug,Loja loja,Dictionary<Dispositivo,bool> enviados)
    {
        lock(trava)
        {
            string arquivo=Arquivo(slug);
            if(!File.Exists(arquivo) || enviados.Count==0) return;
            var estado=Ler<EstadoLoja>(arquivo);
            if(!estado.Mesma(loja)) return;
            for(int i=estado.Inscritos.Count-1;i>=0;i--)
            {
                var d=estado.Inscritos[i];
                if(!enviados.TryGetValue(d,out var remover)) continue;
                if(remover) estado.Inscritos.RemoveAt(i);
                else estado.Inscritos[i]=d with {Pendente=null};
            }
            if(estado.Inscritos.Count==0) File.Delete(arquivo);
            else Gravar(arquivo,estado);
        }
    }
}

internal sealed class MonitorOfertas(Avisos avisos,Central central,Catalogo catalogo,
    IConfiguration config,ILogger<MonitorOfertas> log):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false}) {Timeout=TimeSpan.FromSeconds(12)};
        var push=new PushServiceClient(http);
        do
        {
            try {
                foreach(var slug in avisos.Links())
                {
                    try {
                        var loja=await avisos.Localizar(slug,central,ct);
                        if(loja==null || slug=="demo") continue;
                        var ofertas=await catalogo.Listar(loja,central,ct);
                        var (texto,alvos)=avisos.Preparar(slug,loja,ofertas);
                        if(alvos.Count==0) continue;
                        var keys=avisos.Chaves;
                        using var auth=new VapidAuthentication(keys.Publica,keys.Privada){
                            Subject=config["Avisos:Contato"]??"https://clube.evoluttech.com"};
                        foreach(var grupo in alvos.Chunk(40))
                        {
                            var fim=new Dictionary<Dispositivo,bool>();
                            foreach(var d in grupo)
                            {
                                ct.ThrowIfCancellationRequested();
                                var sub=new PushSubscription{Endpoint=d.Endpoint};
                                sub.SetKey(PushEncryptionKeyName.P256DH,d.P256dh);
                                sub.SetKey(PushEncryptionKeyName.Auth,d.Auth);
                                var payload=JsonSerializer.Serialize(new {titulo=loja.Nome,texto,slug,lote=d.Pendente});
                                try {
                                    await push.RequestPushMessageDeliveryAsync(sub,new PushMessage(payload){TimeToLive=1800},
                                        auth,VapidAuthenticationScheme.Vapid,ct);
                                    fim[d]=false;
                                }
                                catch(PushServiceClientException ex) when(ex.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound)
                                { fim[d]=true; }
                                catch(Exception ex) when(!ct.IsCancellationRequested)
                                { log.LogWarning("Envio de aviso em {Loja}: {Tipo}",slug,ex.GetType().Name); }
                            }
                            avisos.Concluir(slug,loja,fim);
                        }
                    }
                    catch(Exception ex) when(!ct.IsCancellationRequested)
                    { log.LogWarning("Monitor de {Loja}: {Tipo}",slug,ex.GetType().Name); }
                }
            } catch(Exception ex) when(!ct.IsCancellationRequested)
            { log.LogWarning("Verifique a pasta dos avisos: {Tipo}",ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Avisos:Intervalo",60),30,3600)),ct);
        } while(!ct.IsCancellationRequested);
    }
}