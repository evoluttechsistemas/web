using Dapper;

namespace EvolutCRM.Services;

public sealed partial class EvolutVpnService
{
    internal sealed record ResumoTicket(List<Equipamento> Dispositivos,bool PodeConsultar);
    private async Task ValidarVinculoTicket(int emp,string usuario,int ticket,int cliente,HashSet<string> permissoes,CancellationToken ct)
    {
        if(!estado.IsReady||emp<=0||estado.CurrentCompanyId!=emp||string.IsNullOrWhiteSpace(usuario)||
           usuario!=estado.CurrentUser||ticket<=0||cliente<=0||!permissoes.Contains("TICKETS_VISUALIZAR"))
            throw new UnauthorizedAccessException();
        await using var db=Abrir();
        var responsavel=await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition("""
            SELECT ISNULL(Usuario,'') FROM dbo.TicketChamadoC
            WHERE CodEmp=@emp AND Codigo=@ticket AND CodCliente=@cliente
            """,new{emp,ticket,cliente},commandTimeout:6,cancellationToken:ct));
        // Mesmos responsáveis genéricos de TicketVisivelParaMim.
        if(responsavel==null||!estado.IsReady||estado.CurrentCompanyId!=emp||estado.CurrentUser!=usuario)
            throw new UnauthorizedAccessException();
        var nome=responsavel.Trim().ToUpperInvariant();
        if(!permissoes.Contains("TICKETS_VER_TODOS")&&nome!=usuario.Trim().ToUpperInvariant()&&
           nome is not ("" or "NOVO" or "WHATSAPP" or "CLIENTE" or "BOT" or "SISTEMA"))
            throw new UnauthorizedAccessException();
    }

    internal async Task<ResumoTicket> DispositivosTicket(int emp,int ticket,int cliente,CancellationToken ct)
    {
        string usuario=estado.CurrentUser;
        var p=await admin.GetPermissoesUsuarioAsync(usuario);
        await ValidarVinculoTicket(emp,usuario,ticket,cliente,p,ct);
        bool verVpn=p.Contains("ADMIN_ACESSAR")&&p.Contains("ADMIN_VPN_VER");
        await using var db=Abrir();
        var lista=await db.QueryAsync<Equipamento>(new CommandDefinition("""
            SELECT d.DispositivoId Id,r.CodCliente Codigo,ISNULL(c.Nome,N'') Empresa,d.Nome,d.Tipo,
                CASE WHEN @verVpn=1 THEN e.Ip ELSE '' END Ip,d.BloqueioSolicitado Bloqueio,
                CONVERT(bit,CASE WHEN d.ChavePublica IS NULL THEN 0 ELSE 1 END) Registrado,
                x.ContatoUtc Contato,N'' Usuario,N'' Acao,GETUTCDATE() Data,CONVERT(bigint,0) Versao,
                x.HandshakeUtc Handshake,CONVERT(bit,CASE WHEN x.BloqueioAplicado=0 THEN 1 ELSE 0 END) Aplicado
            FROM dbo.EvolutVPN_Rede r
            JOIN dbo.EvolutVPN_Dispositivo d ON d.RedeId=r.RedeId
            JOIN dbo.EvolutVPN_EnderecoIP e ON e.DispositivoId=d.DispositivoId
            JOIN dbo.Cliente c ON c.CodEmp=r.CodEmp AND c.Codigo=r.CodCliente
            LEFT JOIN dbo.EvolutVPN_Conexao x ON x.DispositivoId=d.DispositivoId
            WHERE r.CodEmp=@emp AND r.CodCliente=@cliente
            ORDER BY CASE WHEN d.Tipo='Servidor' THEN 0 ELSE 1 END,d.Nome,d.DispositivoId
            """,new{emp,cliente,verVpn},commandTimeout:6,cancellationToken:ct));
        if(!estado.IsReady||usuario!=estado.CurrentUser||emp!=estado.CurrentCompanyId)throw new UnauthorizedAccessException();
        return new(lista.ToList(),verVpn&&p.Contains("ADMIN_QUERY_CONSULTAR"));
    }
}
