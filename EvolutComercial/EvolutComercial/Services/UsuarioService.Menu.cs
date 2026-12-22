using EvolutTech.Comercial;
using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace EvolutComercial.Services;

public sealed record Acesso(int Empresa,int Restricao,bool Painel,bool Abc,bool Afv=false,int Vendedor=0,int Usuario=0,bool ConsultaEstoque=false,bool RelatorioEstoque=false);
public sealed partial class UsuarioService
{
    private static string Vinculo(ServidorComercial s,int empresa) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{s.Id}\n{s.Ip}\n{s.Instancia}\n{s.Banco}\n{empresa}")));

    internal const string MenuSql = """
        ;WITH sessao AS (
            SELECT u.Codigo AS UsuarioId,e.Codigo AS EmpresaId,ISNULL(u.CodVendedor,0) AS Vendedor,ISNULL(u.CodEmp,0) AS Restricao

        """ + UsuarioAtivo + """

            AND u.Codigo=@codigo
        )
        SELECT CONVERT(int,s.EmpresaId),CONVERT(int,s.Restricao),
            (SELECT MIN(CASE WHEN Valor='S' THEN 1 ELSE 0 END) FROM dbo.UsuarioPermissao
             WHERE CodUsuario=s.UsuarioId AND Tipo='PERMISSAO' AND Grupo='GERAIS' AND Permissao='VisualizaPainelInicial'),
            (SELECT MIN(CASE WHEN Valor='S' THEN 1 ELSE 0 END) FROM dbo.UsuarioPermissao
             WHERE CodUsuario=s.UsuarioId AND Tipo='MODULO' AND Grupo='VENDER' AND Permissao='RelatorioVendas'),
            (SELECT MIN(CASE WHEN Valor='S' THEN 1 ELSE 0 END) FROM dbo.UsuarioPermissao
             WHERE CodUsuario=s.UsuarioId AND Tipo='MODULO' AND Grupo='VENDER' AND Permissao='IntegracaoVendas'),
            CONVERT(int,s.Vendedor),
            -- No desktop CONSULTA_ESTOQUE e RELATORIOS são descrições. Ambas pertencem ao grupo ESTOQUE.
            (SELECT MIN(CASE WHEN Valor='S' THEN 1 ELSE 0 END) FROM dbo.UsuarioPermissao
             WHERE CodUsuario=s.UsuarioId AND Tipo='MODULO' AND Grupo='ESTOQUE' AND Permissao='ConsultaEstoque'),
            (SELECT MIN(CASE WHEN Valor='S' THEN 1 ELSE 0 END) FROM dbo.UsuarioPermissao
             WHERE CodUsuario=s.UsuarioId AND Tipo='MODULO' AND Grupo='ESTOQUE' AND Permissao='RelatorioEstoque')
        FROM sessao s;
        """;

    // A validação e a leitura do relatório usam a mesma conexão da loja em cada requisição.
    public async Task<T> ComLoja<T>(ClaimsPrincipal usuario,CancellationToken ct,Func<SqlConnection,Acesso,Task<T>> executar)
    {
        var cnpj=Documento(usuario.FindFirstValue("CNPJ"));
        var nome=usuario.Identity?.Name;
        var vinculo=usuario.FindFirstValue("Vinculo");
        if(usuario.Identity?.IsAuthenticated!=true || cnpj==null || string.IsNullOrWhiteSpace(nome) ||
           string.IsNullOrEmpty(vinculo) || !int.TryParse(usuario.FindFirstValue(ClaimTypes.NameIdentifier),out var codigo))
            throw new SessaoInvalida();
        var destino=await Resolver(cnpj,ct) ?? throw new SessaoInvalida();
        await using var db=BancoLoja.Criar(destino.Ip,destino.Banco,destino.Porta,destino.Id,destino.Cifra,destino.Instancia);
        using var cmd=new SqlCommand(MenuSql,db){CommandTimeout=10};
        cmd.Parameters.Add("@cnpj",SqlDbType.VarChar,14).Value=cnpj;
        cmd.Parameters.Add("@instancia",SqlDbType.NVarChar,128).Value=destino.Instancia;
        cmd.Parameters.Add("@nome",SqlDbType.NVarChar,150).Value=nome;
        cmd.Parameters.Add("@codigo",SqlDbType.Int).Value=codigo;
        await db.OpenAsync(ct);
        Acesso acesso;
        await using(var r=await cmd.ExecuteReaderAsync(ct))
        {
            if(!await r.ReadAsync(ct) || Vinculo(destino,r.GetInt32(0))!=vinculo) throw new SessaoInvalida();
            acesso=new(r.GetInt32(0),r.GetInt32(1),!r.IsDBNull(2)&&r.GetInt32(2)==1,!r.IsDBNull(3)&&r.GetInt32(3)==1,
                !r.IsDBNull(4)&&r.GetInt32(4)==1,r.GetInt32(5),codigo,
                !r.IsDBNull(6)&&r.GetInt32(6)==1,!r.IsDBNull(7)&&r.GetInt32(7)==1);
            if(await r.ReadAsync(ct)) throw new SessaoInvalida();
        }
        return await executar(db,acesso);
    }
}
public sealed class SessaoInvalida : Exception {}

