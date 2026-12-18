using System.Data;
using Microsoft.Data.SqlClient;

namespace EvolutCRM.Services;

internal static class EncerramentoWhatsApp
{
    internal const string Pergunta = "Seu atendimento foi finalizado. 💙\n\n" +
        "*Como você avalia o atendimento prestado pelo nosso suporte?*\n\n" +
        "1 - BOM 👍\n2 - RUIM 👎\n\nResponda com 1 ou 2. Se quiser, acrescente um comentário como em “1 - Atendimento rápido”.";

    internal static async Task ProcessarAsync(SqlConnection conn, ParametroDinamicoService parametros,
        Func<SqlConnection,int,int,Task<int>> instancia, ILogger logger)
    {
        await conn.OpenAsync();
        using (var sync = new SqlCommand(@"
UPDATE P SET Enviado=CASE WHEN D.StatusWhatsApp IN ('sent','read','delivered') THEN 'S' ELSE 'N' END,
 ErroEnvio=CASE WHEN D.StatusWhatsApp IN ('failed','erro_instancia') THEN D.StatusWhatsApp END
FROM TicketPesquisaSatisfacao P JOIN TicketChamadoD D ON D.Codigo=P.CodMensagemEnvio AND D.CodEmp=P.CodEmp
WHERE P.DataEnvio>=DATEADD(HOUR,-48,GETDATE()) AND
 ((ISNULL(P.Enviado,'N')='N' AND D.StatusWhatsApp IN ('sent','read','delivered'))
 OR (P.ErroEnvio IS NULL AND D.StatusWhatsApp IN ('failed','erro_instancia')))", conn))
            await sync.ExecuteNonQueryAsync();

        var tickets = new List<(int Id,int Empresa,string Destino,string Cabecalho)>();
        using (var cmd = new SqlCommand(@"
SELECT C.Codigo,C.CodEmp,ISNULL(U.TelefoneWhatsApp,''),C.TelefoneWhatsApp
FROM TicketChamadoC C
OUTER APPLY (SELECT TOP 1 TelefoneWhatsApp FROM TicketChamadoD D
 WHERE D.CodEmp=C.CodEmp AND D.CodTicketChamadoC=C.Codigo AND D.EnvioCliente='S'
 AND ISNULL(D.TelefoneWhatsApp,'')<>'' ORDER BY D.DataHora DESC,D.Codigo DESC) U
WHERE C.CodSituacao=3 AND ISNULL(C.ChatInterno,'N')<>'S' AND ISNULL(C.TelefoneWhatsApp,'')<>''
 AND ISNULL(C.DataHoraUltimaGravacao,C.DataHoraAbertura)>=DATEADD(MINUTE,-30,GETDATE())
 AND ((EXISTS(SELECT 1 FROM TicketAvisoConfig A WHERE A.CodEmp=C.CodEmp AND A.Ativo=1
 AND A.AlteradoEm<=ISNULL(C.DataHoraUltimaGravacao,C.DataHoraAbertura))
 AND NOT EXISTS(SELECT 1 FROM TicketAvisoEnvio E WHERE E.CodEmp=C.CodEmp AND E.CodTicket=C.Codigo))
 OR (NOT EXISTS(SELECT 1 FROM TicketPesquisaSatisfacao P WHERE P.CodEmp=C.CodEmp AND P.CodTicketChamadoC=C.Codigo)
 AND NOT EXISTS(SELECT 1 FROM TicketPesquisaSatisfacao P WHERE P.CodEmp=C.CodEmp
 AND P.TelefoneWhatsApp=C.TelefoneWhatsApp AND P.DataEnvio>=DATEADD(HOUR,-24,GETDATE()))))
ORDER BY C.Codigo",conn))
        using (var rd = await cmd.ExecuteReaderAsync())
            while(await rd.ReadAsync()) tickets.Add((rd.GetInt32(0),rd.GetInt32(1),rd.GetString(2),rd.GetString(3)));

        var pesquisas = new Dictionary<int,bool>();
        foreach (var (id,emp,destino,cabecalho) in tickets)
        {
            try
            {
                var tel = new string(destino.Where(char.IsAsciiDigit).ToArray());
                if (tel.Length is not (12 or 13)) tel = new string(cabecalho.Where(char.IsAsciiDigit).ToArray());
                if (tel.Length is not (12 or 13)) continue;
                if (!pesquisas.TryGetValue(emp,out var pesquisar))
                    pesquisas[emp] = pesquisar = await parametros.BuscarBoolAsync(emp,
                        FinalizacaoAutomaticaService.ParamPesquisa,"TICKET",FinalizacaoAutomaticaService.DescPesquisa,false);
                int canal = await instancia(conn,id,emp);
                // Transações separadas: a falha de um anexo não cancela a pesquisa.
                foreach (var aviso in new[]{false,true})
                {
                    if (!aviso && !pesquisar) continue;
                    try
                    {
                        using var cmd = new SqlCommand(Inicio + (aviso ? Aviso : Pesquisa) + Fim,conn);
                        cmd.Parameters.Add("@Id",SqlDbType.Int).Value=id;
                        cmd.Parameters.Add("@Emp",SqlDbType.Int).Value=emp;
                        cmd.Parameters.Add("@Tel",SqlDbType.VarChar,30).Value=tel;
                        cmd.Parameters.Add("@Inst",SqlDbType.Int).Value=canal>0 ? canal : DBNull.Value;
                        cmd.Parameters.Add("@Texto",SqlDbType.NVarChar,1000).Value=Pergunta;
                        using var tx=conn.BeginTransaction();
                        cmd.Transaction=tx;
                        await cmd.ExecuteNonQueryAsync();
                        tx.Commit();
                    }
                    catch(Exception ex) { logger.LogError(ex,"Falha no encerramento do ticket {Id}, aviso={Aviso}",id,aviso); }
                }
            }
            catch(Exception ex) { logger.LogError(ex,"Falha ao preparar encerramento do ticket {Id}",id); }
        }
    }

    private const string Inicio = @"
DECLARE @Data datetime;
SELECT @Data=ISNULL(DataHoraUltimaGravacao,DataHoraAbertura) FROM TicketChamadoC WITH(UPDLOCK,HOLDLOCK)
WHERE Codigo=@Id AND CodEmp=@Emp AND CodSituacao=3 AND ISNULL(ChatInterno,'N')<>'S';
IF @Data>=DATEADD(MINUTE,-30,GETDATE())
BEGIN
";
    private const string Fim = "\nEND";
    internal const string Pesquisa = @"
IF NOT EXISTS(SELECT 1 FROM TicketPesquisaSatisfacao WITH(UPDLOCK,HOLDLOCK)
 WHERE CodEmp=@Emp AND (CodTicketChamadoC=@Id OR (TelefoneWhatsApp=@Tel AND DataEnvio>=DATEADD(HOUR,-24,GETDATE()))))
BEGIN
 INSERT INTO TicketChamadoD (CodTicketChamadoC,Anotacao,DataHora,Usuario,TelefoneWhatsApp,CodInstancia,LidoSuporte,EnvioCliente,CodEmp)
 VALUES(@Id,@Texto,GETDATE(),'PESQUISA',@Tel,@Inst,'S','N',@Emp);
 INSERT INTO TicketPesquisaSatisfacao(CodTicketChamadoC,TelefoneWhatsApp,DataEnvio,Enviado,Respondido,CodEmp,Modelo,CodMensagemEnvio)
 VALUES(@Id,@Tel,GETDATE(),'N','N',@Emp,'B',CAST(SCOPE_IDENTITY() AS int));
END";
    internal const string Aviso = @"
IF NOT EXISTS(SELECT 1 FROM TicketAvisoEnvio WITH(UPDLOCK,HOLDLOCK) WHERE CodEmp=@Emp AND CodTicket=@Id)
BEGIN
 INSERT INTO TicketChamadoD (CodTicketChamadoC,Anotacao,DataHora,Usuario,TelefoneWhatsApp,CodInstancia,LidoSuporte,EnvioCliente,CodEmp,
 Imagem,NomeImagem,Video,VideoMimeType,VideoFileName)
 SELECT @Id,Texto,GETDATE(),'PESQUISA',@Tel,@Inst,'S','N',@Emp,
 CASE WHEN Nome IN ('aviso.png','aviso.jpg') THEN Midia END,
 CASE WHEN Nome IN ('aviso.png','aviso.jpg') THEN Nome END,
 CASE WHEN Nome='aviso.mp4' THEN Midia END,CASE WHEN Nome='aviso.mp4' THEN 'video/mp4' END,
 CASE WHEN Nome='aviso.mp4' THEN Nome END
 FROM TicketAvisoConfig WHERE CodEmp=@Emp AND Ativo=1 AND AlteradoEm<=@Data;
 IF @@ROWCOUNT=1 INSERT INTO TicketAvisoEnvio(CodEmp,CodTicket,CodMensagem) VALUES(@Emp,@Id,CAST(SCOPE_IDENTITY() AS int));
END";
}
