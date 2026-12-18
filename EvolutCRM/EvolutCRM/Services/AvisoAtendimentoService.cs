using System.Data;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

internal sealed record AvisoAtual(bool Ativo,string Texto,string? Nome,byte[]? Versao);
internal sealed class AvisoAtendimentoService(IConfiguration config,UserState state,AdminService admin)
{
    internal const int Limite = 16*1024*1024;
    private async Task Autorizar(int emp)
    {
        if(emp<=0 || emp!=state.CurrentCompanyId ||
           !await admin.UsuarioTemPermissaoAsync(state.CurrentUser,"CADASTROS_PARAMETROS_VISUALIZAR") ||
           !await admin.UsuarioTemPermissaoAsync(state.CurrentUser,"CADASTROS_PARAMETROS_EDITAR") ||
           emp!=state.CurrentCompanyId) throw new UnauthorizedAccessException();
    }

    internal async Task<AvisoAtual> Ler(int emp)
    {
        await Autorizar(emp);
        using var con=new SqlConnection(config.GetConnectionString("Connection"));
        await con.OpenAsync();
        using var cmd=new SqlCommand("SELECT Ativo,Texto,Nome,Versao FROM TicketAvisoConfig WHERE CodEmp=@Emp",con);
        cmd.Parameters.AddWithValue("@Emp",emp);
        using var r=await cmd.ExecuteReaderAsync();
        if(!await r.ReadAsync()) return new(false,"",null,null);
        return new(r.GetBoolean(0),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2),(byte[])r[3]);
    }

    internal static string Identificar(byte[] bytes)
    {
        if(bytes.Length>Limite || bytes.Length<12) throw new InvalidDataException();
        var b=bytes.AsSpan();
        if(b.Slice(4,4).SequenceEqual("ftyp"u8) &&
           new[]{"mp41","mp42","isom","iso2","avc1","M4V "}.Contains(System.Text.Encoding.ASCII.GetString(bytes,8,4))) return "aviso.mp4";
        if(bytes.Length<=5*1024*1024)
        {
            if(b.StartsWith(new byte[]{255,216,255})) return "aviso.jpg";
            if(b.StartsWith(new byte[]{137,80,78,71,13,10,26,10})) return "aviso.png";
        }
        throw new InvalidDataException();
    }

    internal async Task Salvar(int emp,AvisoAtual atual,bool ativo,string texto,bool remover,byte[]? arquivo)
    {
        await Autorizar(emp);
        texto=texto.Trim();
        var nome=arquivo!=null ? Identificar(arquivo) : remover ? null : atual.Nome;
        if(texto.Length>1000 || (ativo && texto.Length==0 && nome==null)) throw new InvalidDataException();
        using var con=new SqlConnection(config.GetConnectionString("Connection"));
        await con.OpenAsync();
        using var cmd=new SqlCommand(@"
IF @Versao IS NULL
 INSERT INTO TicketAvisoConfig(CodEmp,Ativo,Texto,Nome,Midia,AlteradoEm)
 VALUES(@Emp,@Ativo,@Texto,@Nome,@Midia,GETDATE())
ELSE
 UPDATE TicketAvisoConfig SET Ativo=@Ativo, Texto=@Texto, Nome=@Nome,
 Midia=CASE WHEN @Nome IS NULL THEN NULL WHEN @Midia IS NULL THEN Midia ELSE @Midia END,
 AlteradoEm=GETDATE() WHERE CodEmp=@Emp AND Versao=@Versao;",con);
        cmd.Parameters.AddWithValue("@Emp",emp);
        cmd.Parameters.AddWithValue("@Ativo",ativo);
        cmd.Parameters.Add("@Texto",SqlDbType.NVarChar,1000).Value=texto;
        cmd.Parameters.Add("@Nome",SqlDbType.VarChar,20).Value=(object?)nome??DBNull.Value;
        cmd.Parameters.Add("@Midia",SqlDbType.VarBinary,-1).Value=(object?)arquivo??DBNull.Value;
        cmd.Parameters.Add("@Versao",SqlDbType.Binary,8).Value=(object?)atual.Versao??DBNull.Value;
        if(await cmd.ExecuteNonQueryAsync()!=1) throw new DBConcurrencyException();
    }
}
