using Microsoft.Data.SqlClient;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace EvolutComercial.Services;

public sealed record ItemAfv(int Codigo,decimal Quantidade,decimal Preco);
public sealed record PedidoAfv(Guid Chave,int Cliente,int Forma,string Tipo,int Parcelas,int Dias,
    bool Entrega,string? Nota,decimal Total,ItemAfv[] Itens);

internal static class VendaExterna
{
    static void Param(SqlCommand cmd,string nome,SqlDbType tipo,object valor,int tamanho=0)
    {
        var p=cmd.Parameters.Add("@"+nome,tipo);
        if(tamanho>0)p.Size=tamanho;
        p.Value=valor;
    }

    static string Origem(Acesso a)=>"AFV WEB "+a.Usuario+" ";
    public static async Task<object[]> Ler(SqlConnection db,Acesso a,string lista,string? termo,CancellationToken ct)
    {
        if(!a.Afv)throw new UnauthorizedAccessException();
        string texto=termo?.Trim()??"";
        if(texto.Length>80)throw new FiltroInvalido("A busca deve ter até 80 caracteres.");
        using var cmd=new SqlCommand(lista switch{
            "clientes"=>SqlAfv.Clientes,"produtos"=>SqlAfv.Produtos,
            "formas"=>SqlAfv.Formas,"recentes"=>SqlAfv.Recentes,
            _=>throw new FiltroInvalido("Consulta inválida.")
        },db){CommandTimeout=15};
        Param(cmd,"emp",SqlDbType.Int,a.Empresa);
        Param(cmd,"vendedor",SqlDbType.Int,a.Vendedor);
        Param(cmd,"origem",SqlDbType.VarChar,Origem(a)+"%",50);
        Param(cmd,"id",SqlDbType.Int,int.TryParse(texto,out int id)?id:DBNull.Value);
        var numero=texto.Replace(".","").Replace("/","").Replace("-","").Replace(" ","");
        Param(cmd,"numero",SqlDbType.VarChar,numero.Length>0&&numero.All(char.IsAsciiDigit)?numero:DBNull.Value,80);
        Param(cmd,"busca",SqlDbType.NVarChar,"%"+texto.Replace("[","[[]").Replace("%","[%]").Replace("_","[_]")+"%",250);
        var dados=new List<object>();
        await using var r=await cmd.ExecuteReaderAsync(ct);
        string S(int i)=>r[i].ToString()?.Trim()??"";
        int I(int i)=>Convert.ToInt32(r[i]);
        decimal D(int i)=>Convert.ToDecimal(r[i]);
        while(await r.ReadAsync(ct)){
            object item=lista switch {
                "clientes"=>new{codigo=I(0),nome=S(1),apelido=S(2),endereco=string.Join(", ",new[]{S(3),S(4),S(5),S(6)}.Where(x=>x.Length>0)),telefone=S(7)},
                "produtos"=>new{codigo=I(0),nome=S(1),unidade=S(2),preco=D(3),estoque=D(4),fracionado=S(5)=="S",secao=S(6),foto=I(7)==1},
                "formas"=>new{codigo=I(0),nome=S(1),tipo=S(2),parcelas=I(3),dias=I(4)},
                _=>new{numero=S(0),cliente=S(1),total=D(2),situacao=S(3),data=Convert.ToDateTime(r[4]).ToString("dd/MM HH:mm")}
            };
            dados.Add(item);
        }
        return dados.ToArray();
    }

    internal static (string Id,string Assinatura) Validar(Acesso a,PedidoAfv f)
    {
        if(!a.Afv)throw new UnauthorizedAccessException();
        if(f.Chave==Guid.Empty||f.Cliente<=0||f.Forma<=0||f.Tipo is not ("DIN" or "PIX" or "CHV" or "CHP" or "CRC" or "CRD")
           ||f.Itens is not {Length:>0 and <=500}||f.Nota?.Length>150||f.Total<=0||f.Total>999999999.99m)
            throw new FiltroInvalido("Confira o cliente, a forma de pagamento e os itens do pedido.");
        var ids=new HashSet<int>();
        decimal total=0;
        foreach(var l in f.Itens){
            if(l==null||l.Codigo<=0||!ids.Add(l.Codigo)||l.Quantidade<=0||l.Quantidade>999999.999m||
               decimal.Round(l.Quantidade,3)!=l.Quantidade||l.Preco<=0||l.Preco>999999999.99m||decimal.Round(l.Preco,2)!=l.Preco)
                throw new FiltroInvalido("Confira as quantidades e os preços dos itens.");
            var valor=decimal.Round(l.Quantidade*l.Preco,2,MidpointRounding.AwayFromZero);
            if(valor==0)throw new FiltroInvalido("Um item ficou com valor inferior a um centavo.");
            total+=valor;
        }
        if(f.Total!=total)throw new FiltroInvalido("Total divergente. Confira os itens.");
        var chave=$"{a.Empresa}/{a.Usuario}/{f.Chave:N}";
        var hash=SHA256.HashData(Encoding.UTF8.GetBytes(chave));
        var id=(500000000+BitConverter.ToUInt32(hash,0)%500000000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var conteudo=System.Text.Json.JsonSerializer.Serialize(f);
        return(id,Origem(a)+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(conteudo)))[..20]);
    }

    public static async Task<object> Gravar(SqlConnection db,Acesso a,PedidoAfv f,CancellationToken ct)
    {
        var (id,assinatura)=Validar(a,f);
        var xml=new XElement("itens",f.Itens.Select(l=>new XElement("i",new XAttribute("c",l.Codigo),
            new XAttribute("q",l.Quantidade),new XAttribute("p",l.Preco))));
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        using var cmd=new SqlCommand(SqlAfv.Gravar,db,tx){CommandTimeout=35};
        Param(cmd,"emp",SqlDbType.Int,a.Empresa);
        Param(cmd,"usuario",SqlDbType.Int,a.Usuario);
        Param(cmd,"vendedor",SqlDbType.Int,a.Vendedor);
        Param(cmd,"id",SqlDbType.VarChar,id,12);
        Param(cmd,"recurso",SqlDbType.NVarChar,"Comercial.AFV."+id,60);
        Param(cmd,"assinatura",SqlDbType.NVarChar,assinatura,60);
        Param(cmd,"forma",SqlDbType.Int,f.Forma);
        Param(cmd,"tipoEsperado",SqlDbType.VarChar,f.Tipo,12);
        Param(cmd,"parcelasEsperadas",SqlDbType.Int,f.Parcelas);
        Param(cmd,"diasEsperados",SqlDbType.Int,f.Dias);
        Param(cmd,"itens",SqlDbType.Xml,xml.ToString(SaveOptions.DisableFormatting));
        Param(cmd,"quantos",SqlDbType.Int,f.Itens.Length);
        Param(cmd,"total",SqlDbType.Decimal,f.Total);
        Param(cmd,"cliente",SqlDbType.Int,f.Cliente);
        Param(cmd,"nota",SqlDbType.NVarChar,f.Nota?.Trim()??"",150);
        Param(cmd,"entrega",SqlDbType.Bit,f.Entrega);
        var status=Convert.ToString(await cmd.ExecuteScalarAsync(ct));
        if(status=="ACESSO")throw new UnauthorizedAccessException();
        if(status is not ("OK" or "REPETIDO")){
            throw new FiltroInvalido(status switch {
                "CLIENTE"=>"Cliente indisponível. Confira o endereço de entrega e as restrições de crediário.",
                "FORMA"=>"A condição de pagamento mudou. Atualize as formas e selecione novamente.",
                "PRODUTO"=>"Um produto foi desativado, mudou de preço ou não permite essa quantidade. Confira os itens e adicione novamente o produto alterado.",
                "CONFLITO"=>"Número já usado por outro pedido. Confira os pedidos recentes antes de iniciar outro.",
                "OCUPADO"=>"Pedido em processamento. Aguarde e confirme novamente.",
                _=>"Não foi possível registrar o pedido completo. Nenhum item foi gravado."
            });
        }
        await tx.CommitAsync(CancellationToken.None);
        return new{numero=id,total=f.Total,repetido=status=="REPETIDO"};
    }
}
