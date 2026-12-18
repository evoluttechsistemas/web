SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH('dbo.TicketPesquisaSatisfacao','Modelo') IS NULL
    ALTER TABLE dbo.TicketPesquisaSatisfacao ADD Modelo char(1) NULL;
IF OBJECT_ID('dbo.TicketAvisoConfig','U') IS NULL
CREATE TABLE dbo.TicketAvisoConfig (
 CodEmp int NOT NULL PRIMARY KEY, Ativo bit NOT NULL, Texto nvarchar(1000) NOT NULL,
 Nome varchar(20) NULL, Midia varbinary(max) NULL, AlteradoEm datetime NOT NULL,
 Versao rowversion NOT NULL
);
IF OBJECT_ID('dbo.TicketAvisoEnvio','U') IS NULL
CREATE TABLE dbo.TicketAvisoEnvio (
 CodEmp int NOT NULL, CodTicket int NOT NULL, CodMensagem int NOT NULL,
 CriadoEm datetime NOT NULL DEFAULT GETDATE(), PRIMARY KEY(CodEmp,CodTicket)
);
COMMIT TRANSACTION;
