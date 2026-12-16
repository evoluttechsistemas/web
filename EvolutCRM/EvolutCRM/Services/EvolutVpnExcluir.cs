using Dapper;

namespace EvolutCRM.Services;

// Excluir cadastro feito por engano (servidor ou estação que NUNCA foi instalado).
// Apaga de vez: some da lista, o IP sai de uso e o código gerado deixa de valer.
// Equipamento já instalado não passa por aqui (use "Remover estação" ou "Solicitar bloqueio"),
// porque ele tem credencial e conexão registradas na central.
public sealed partial class EvolutVpnService
{
    public async Task ExcluirCadastro(int empresa, int id, long versao, string ip)
    {
        var ctx = await Validar(empresa, true);
        await using var db = Abrir();
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        var r = await db.QuerySingleOrDefaultAsync<int>("""
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            DECLARE @rede int;
            SELECT @rede=d.RedeId FROM dbo.EvolutVPN_Dispositivo d WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.EvolutVPN_Rede r ON r.RedeId=d.RedeId
            JOIN dbo.EvolutVPN_EnderecoIP e WITH(UPDLOCK,HOLDLOCK) ON e.DispositivoId=d.DispositivoId
            WHERE d.DispositivoId=@id AND r.CodEmp=@Emp AND e.Ip=@ip AND d.ChavePublica IS NULL;
            IF @rede IS NULL OR @versao<=0 OR @versao<>ISNULL((SELECT MAX(LogId)
                FROM dbo.EvolutVPN_Log WITH(UPDLOCK,HOLDLOCK) WHERE DispositivoId=@id),0)
            BEGIN SELECT 0; RETURN; END;
            -- só o que nunca foi instalado: sem credencial, sem conexão e nenhum código usado
            IF EXISTS(SELECT 1 FROM dbo.EvolutVPN_Credencial WHERE DispositivoId=@id)
               OR EXISTS(SELECT 1 FROM dbo.EvolutVPN_Conexao WHERE DispositivoId=@id)
               OR EXISTS(SELECT 1 FROM dbo.EvolutVPN_TokenInstalacao WHERE DispositivoId=@id AND UsadoUtc IS NOT NULL)
            BEGIN SELECT -1; RETURN; END;
            DELETE FROM dbo.EvolutVPN_TokenInstalacao WHERE DispositivoId=@id;
            DELETE FROM dbo.EvolutVPN_Autorizacao WHERE RedeId=@rede AND (Origem=@id OR Destino=@id);
            DELETE FROM dbo.EvolutVPN_Comercial WHERE DispositivoId=@id;
            DELETE FROM dbo.EvolutVPN_EnderecoIP WHERE DispositivoId=@id;
            DELETE FROM dbo.EvolutVPN_Log WHERE DispositivoId=@id;
            DELETE FROM dbo.EvolutVPN_Dispositivo WHERE DispositivoId=@id AND RedeId=@rede AND ChavePublica IS NULL;
            IF @@ROWCOUNT<>1 BEGIN SELECT 0; RETURN; END;
            SELECT 1;
            """, new { ctx.Emp, id, versao, ip }, tx);
        if (r == -1) throw new Aviso("Este equipamento já foi instalado. Use \"Remover estação\" ou \"Solicitar bloqueio\".");
        if (r != 1) throw new Aviso("O cadastro mudou ou já foi excluído. Atualize a lista.");
        await tx.CommitAsync();
        // O histórico do equipamento sai junto com ele; fica registrado aqui quem excluiu
        LogHelper.Log($"[EVOLUTVPN] Cadastro excluído por {ctx.Usuario}: dispositivo {id} · IP {ip} · empresa {ctx.Emp}");
    }
}
