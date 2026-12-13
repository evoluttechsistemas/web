using EvolutTech.Comercial;
using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;

namespace EvolutComercial.Services;

public sealed partial class UsuarioService
{
    // Uma troca de banco, dispositivo ou empresa no Help exige nova autenticação.
    private static string Vinculo(ServidorComercial s,int empresa) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{s.Id}\n{s.Ip}\n{s.Instancia}\n{s.Banco}\n{empresa}")));

    internal const string MenuSql = """
        ;WITH sessao AS (
            SELECT u.Codigo AS UsuarioId,e.Codigo AS EmpresaId,COUNT(*) OVER() AS Total

        """ + UsuarioAtivo + """

            AND u.Codigo=@codigo
        )
        SELECT CONVERT(int,s.EmpresaId),p.Grupo,p.Permissao
        FROM sessao s
        LEFT JOIN (
            SELECT CodUsuario,Grupo,Permissao
            FROM dbo.UsuarioPermissao
            WHERE CodUsuario=@codigo AND Tipo='MODULO'
            GROUP BY CodUsuario,Grupo,Permissao
            HAVING MIN(CASE WHEN Valor='S' THEN 1 ELSE 0 END)=1
        ) p ON p.CodUsuario=s.UsuarioId
        AND (p.Permissao NOT IN ('FechamentoPedidoCliente','ControlePagamento','ControleTransporte')
             OR EXISTS (SELECT 1 FROM dbo.ParametroDinamico
                 WHERE CodEmp=s.EmpresaId AND Grupo='GERAL'
                 AND Parametro='UTILIZA_APLICACAO_FECHAMENTO_PEDIDO_CLIENTE' AND Valor='S'))
        AND (p.Permissao<>'FechamentoVendas' OR EXISTS (SELECT 1 FROM dbo.ParametroDinamico
                 WHERE CodEmp=s.EmpresaId AND Grupo='VENDA'
                 AND Parametro='FECHAMENTO_VENDA_SEPARADO' AND Valor='S'))
        WHERE s.Total=1;
        """;

    public async Task<GrupoMenu[]?> CarregarMenu(ClaimsPrincipal usuario,CancellationToken cancelamento)
    {
        var cnpj=Documento(usuario.FindFirstValue("CNPJ"));
        var nome=usuario.Identity?.Name;
        var vinculo=usuario.FindFirstValue("Vinculo");
        if(usuario.Identity?.IsAuthenticated!=true || cnpj==null || string.IsNullOrWhiteSpace(nome) ||
           string.IsNullOrEmpty(vinculo) || !int.TryParse(usuario.FindFirstValue(ClaimTypes.NameIdentifier),out var codigo))
            return null;
        using var prazo=CancellationTokenSource.CreateLinkedTokenSource(cancelamento);
        prazo.CancelAfter(TimeSpan.FromSeconds(15));
        var ct=prazo.Token;
        var etapa="Help";
        try
        {
            var destino=await Resolver(cnpj,ct);
            if(destino==null) return null;
            etapa="loja";
            await using var db=BancoLoja.Criar(destino.Ip,destino.Banco,1433,destino.Id,destino.Cifra,destino.Instancia);
            await using var cmd=new SqlCommand(MenuSql,db){CommandTimeout=6};
            cmd.Parameters.Add("@cnpj",SqlDbType.VarChar,14).Value=cnpj;
            cmd.Parameters.Add("@instancia",SqlDbType.NVarChar,128).Value=destino.Instancia;
            cmd.Parameters.Add("@nome",SqlDbType.NVarChar,150).Value=nome;
            cmd.Parameters.Add("@codigo",SqlDbType.Int).Value=codigo;
            await db.OpenAsync(ct);
            await using var r=await cmd.ExecuteReaderAsync(ct);
            if(!await r.ReadAsync(ct) || Vinculo(destino,r.GetInt32(0))!=vinculo) return null;
            var permitidos=new HashSet<(string,string)>();
            do
            {
                if(!r.IsDBNull(1) && !r.IsDBNull(2))
                    permitidos.Add((r.GetString(1).TrimEnd().ToUpperInvariant(),r.GetString(2).TrimEnd().ToUpperInvariant()));
            } while(await r.ReadAsync(ct));
            return Catalogo.Filtrar(permitidos);
        }
        catch(Exception ex) when(!cancelamento.IsCancellationRequested)
        {
            log.LogWarning("Menu indisponível em {Etapa}. Tipo {Tipo}, SQL {Codigo}",etapa,ex.GetType().Name,(ex as SqlException)?.Number);
            throw new LoginIndisponivel();
        }
    }
}