-- SQL Server 2008. Executar uma vez na base administrativa do Help.
SET XACT_ABORT ON;
IF OBJECT_ID('dbo.EvolutVPN_CentralEstado','V') IS NULL
BEGIN
    RAISERROR('Confira a base do Help e a instalacao da central VPN.',16,1);
    RETURN;
END;
IF OBJECT_ID('dbo.EvolutVPN_Comercial','U') IS NULL
BEGIN
    CREATE TABLE dbo.EvolutVPN_Comercial(
        RedeId int NOT NULL,
        DispositivoId int NOT NULL PRIMARY KEY,
        Cnpj varchar(14) NOT NULL,
        Banco nvarchar(128) NOT NULL,
        Porta int NOT NULL CHECK(Porta BETWEEN 1 AND 65535),
        Instancia nvarchar(128) NOT NULL,
        Ativo bit NOT NULL DEFAULT 0,
        Versao int NOT NULL DEFAULT 1,
        AlteracaoUtc datetime NOT NULL DEFAULT GETUTCDATE(),
        FOREIGN KEY (RedeId,DispositivoId) REFERENCES dbo.EvolutVPN_Dispositivo(RedeId,DispositivoId)
    );
END;
IF COL_LENGTH('dbo.EvolutVPN_Comercial','SenhaProtegida') IS NULL
    ALTER TABLE dbo.EvolutVPN_Comercial ADD SenhaProtegida varbinary(max) NULL;
