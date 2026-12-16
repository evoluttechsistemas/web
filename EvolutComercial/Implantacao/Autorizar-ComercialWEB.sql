-- Executar uma vez no SSMS da central, instância EVOLUTTECH. Compatível com SQL Server 2008.
USE [Evolut];
GO
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
IF DB_NAME()<>N'Evolut' OR ISNULL(CAST(SERVERPROPERTY('InstanceName') AS nvarchar(128)),N'')<>N'EVOLUTTECH'
BEGIN
    RAISERROR(N'Conecte o SSMS à instância EVOLUTTECH e ao banco Evolut.',16,1);
    RETURN;
END;
IF OBJECT_ID(N'dbo.EvolutVPN_CentralEstado',N'V') IS NULL OR
   COL_LENGTH(N'dbo.EvolutVPN_Comercial',N'SenhaProtegida') IS NULL
BEGIN
    RAISERROR(N'Confira o banco do Help. Faltam a visão da VPN ou a coluna SenhaProtegida.',16,1);
    RETURN;
END;
BEGIN TRY
    BEGIN TRANSACTION;
    IF NOT EXISTS(SELECT 1 FROM sys.server_principals WHERE name=N'IIS APPPOOL\ComercialWEB')
        CREATE LOGIN [IIS APPPOOL\ComercialWEB] FROM WINDOWS;
    IF USER_ID(N'IIS APPPOOL\ComercialWEB') IS NULL
        CREATE USER [IIS APPPOOL\ComercialWEB] FOR LOGIN [IIS APPPOOL\ComercialWEB];
    IF NOT EXISTS(SELECT 1 FROM sys.database_principals dp JOIN sys.server_principals sp ON dp.sid=sp.sid
        WHERE dp.name=N'IIS APPPOOL\ComercialWEB' AND sp.name=N'IIS APPPOOL\ComercialWEB' AND sp.type='U' AND sp.is_disabled=0)
        RAISERROR(N'Confira o usuário Windows do pool ComercialWEB.',16,1);
    IF OBJECT_ID(N'dbo.EvolutComercial_ResolverServidorVPN',N'P') IS NULL
        EXEC(N'CREATE PROCEDURE dbo.EvolutComercial_ResolverServidorVPN AS RETURN;');
    EXEC(N'ALTER PROCEDURE dbo.EvolutComercial_ResolverServidorVPN @cnpj varchar(14)
    AS
    BEGIN
        SET NOCOUNT ON;
        IF LEN(@cnpj)<>14 OR @cnpj LIKE ''%[^0-9]%'' RETURN;
        ;WITH candidatos AS (
            SELECT r.CodCliente,ip.Ip,b.Banco,b.Instancia,d.DispositivoId,b.SenhaProtegida,b.Porta,
                CASE WHEN v.Liberado=1 AND cr.AplicadaUtc IS NOT NULL AND b.Ativo=1
                     AND b.Cnpj=@cnpj AND b.Porta BETWEEN 1 AND 65535 THEN 1 ELSE 0 END AS Disponivel,
                COUNT(*) OVER () AS Quantidade
            FROM dbo.EvolutVPN_Rede r
            JOIN dbo.Cliente c ON c.CodEmp=r.CodEmp AND c.Codigo=r.CodCliente
            JOIN dbo.EvolutVPN_Dispositivo d ON d.RedeId=r.RedeId AND d.Tipo=''Servidor''
            LEFT JOIN dbo.EvolutVPN_EnderecoIP ip ON ip.DispositivoId=d.DispositivoId
            LEFT JOIN dbo.EvolutVPN_CentralEstado v ON v.DispositivoId=d.DispositivoId
            LEFT JOIN dbo.EvolutVPN_Credencial cr ON cr.DispositivoId=d.DispositivoId
            LEFT JOIN dbo.EvolutVPN_Comercial b ON b.DispositivoId=d.DispositivoId AND b.RedeId=r.RedeId
            WHERE ISNULL(c.Inativo,''N'')<>''S''
              AND REPLACE(REPLACE(REPLACE(REPLACE(c.Cpf,''.'',''''),''/'',''''),''-'',''''),'' '','''')=@cnpj
        )
        SELECT CodCliente,Ip,Disponivel,Banco,Instancia,DispositivoId,SenhaProtegida,Porta
        FROM candidatos WHERE Quantidade=1 AND Disponivel=1;
    END;');
    GRANT EXECUTE ON OBJECT::dbo.EvolutComercial_ResolverServidorVPN TO [IIS APPPOOL\ComercialWEB];
    COMMIT TRANSACTION;
    PRINT N'Acesso do ComercialWEB autorizado no banco Evolut.';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
    DECLARE @msg nvarchar(2048);
    SELECT @msg=ERROR_MESSAGE();
    RAISERROR(N'%s',16,1,@msg);
    RETURN;
END CATCH;
GO

