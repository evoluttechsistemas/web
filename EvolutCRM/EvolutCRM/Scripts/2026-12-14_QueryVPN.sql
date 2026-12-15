-- Executar uma vez no banco administrativo do Help (Evolut), nunca nas lojas.
IF OBJECT_ID(N'dbo.EvolutVPN_QueryLog',N'U') IS NULL
BEGIN
    CREATE TABLE dbo.EvolutVPN_QueryLog(
        LogId bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
        InicioUtc datetime NOT NULL DEFAULT GETUTCDATE(),
        FimUtc datetime NULL,
        CodEmp int NOT NULL, CodCliente int NOT NULL, DispositivoId int NOT NULL,
        Usuario nvarchar(150) NOT NULL, Banco nvarchar(128) NOT NULL,
        Instancia nvarchar(128) NOT NULL, Ip varchar(45) NOT NULL,
        Operacao nvarchar(20) NOT NULL, Tabela nvarchar(128) NOT NULL,
        ComandoHash char(64) NOT NULL, Motivo nvarchar(200) NOT NULL,
        Situacao nvarchar(40) NOT NULL, Linhas int NULL
    );
    CREATE INDEX IX_QueryLog_Empresa ON dbo.EvolutVPN_QueryLog(CodEmp,DispositivoId,InicioUtc);
END;
