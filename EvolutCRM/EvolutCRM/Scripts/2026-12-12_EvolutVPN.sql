-- Executar na base do Help (Connection). SQL Server 2008. Não altera Cliente.
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;
BEGIN TRY
 BEGIN TRANSACTION;
 IF OBJECT_ID('dbo.Cliente','U') IS NULL OR COL_LENGTH('dbo.Cliente','CodEmp') IS NULL
    OR COL_LENGTH('dbo.Cliente','Codigo') IS NULL OR COL_LENGTH('dbo.Cliente','Nome') IS NULL
    OR COL_LENGTH('dbo.Cliente','Inativo') IS NULL
    RAISERROR('Confira a base do Help e o cadastro dbo.Cliente.',16,1);

 IF OBJECT_ID('dbo.EvolutVPN_Configuracao','U') IS NULL
 BEGIN
  CREATE TABLE dbo.EvolutVPN_Configuracao(
   Id int PRIMARY KEY CHECK(Id=1), Versao int NOT NULL,
   Proximo int NOT NULL CHECK(Proximo BETWEEN 0 AND 64770)
  );
  -- Reservar 10.100.0.* para central e piloto. De 10.100.1.1 a 10.100.255.254.
  INSERT dbo.EvolutVPN_Configuracao VALUES(1,1,0);

  CREATE TABLE dbo.EvolutVPN_Rede(
   RedeId int IDENTITY PRIMARY KEY, CodEmp int NOT NULL, CodCliente int NOT NULL,
   CriadaUtc datetime NOT NULL DEFAULT GETUTCDATE(), UNIQUE(CodEmp,CodCliente)
  );
  CREATE TABLE dbo.EvolutVPN_Dispositivo(
   DispositivoId int IDENTITY PRIMARY KEY,
   RedeId int NOT NULL REFERENCES dbo.EvolutVPN_Rede(RedeId),
   Nome nvarchar(80) NOT NULL, Tipo varchar(12) NOT NULL CHECK(Tipo IN ('Servidor','Estacao')),
   BloqueioSolicitado bit NOT NULL DEFAULT 0, ChavePublica binary(32) NULL,
   CriadoUtc datetime NOT NULL DEFAULT GETUTCDATE(),
   UNIQUE(RedeId,Nome), UNIQUE(RedeId,DispositivoId)
  );
  CREATE UNIQUE INDEX UX_EvolutVPN_Chave ON dbo.EvolutVPN_Dispositivo(ChavePublica)
    WHERE ChavePublica IS NOT NULL;
  CREATE TABLE dbo.EvolutVPN_EnderecoIP(
   DispositivoId int PRIMARY KEY REFERENCES dbo.EvolutVPN_Dispositivo(DispositivoId),
   Ip varchar(15) NOT NULL UNIQUE
  );
  CREATE TABLE dbo.EvolutVPN_Autorizacao(
   RedeId int NOT NULL, Origem int NOT NULL, Destino int NOT NULL,
   PortaTcp int NOT NULL CHECK(PortaTcp BETWEEN 1 AND 65535),
   Ativa bit NOT NULL DEFAULT 0, CHECK(Origem<>Destino),
   PRIMARY KEY(RedeId,Origem,Destino,PortaTcp),
   FOREIGN KEY(RedeId,Origem) REFERENCES dbo.EvolutVPN_Dispositivo(RedeId,DispositivoId),
   FOREIGN KEY(RedeId,Destino) REFERENCES dbo.EvolutVPN_Dispositivo(RedeId,DispositivoId)
  );
  CREATE TABLE dbo.EvolutVPN_TokenInstalacao(
   TokenHash binary(32) PRIMARY KEY,
   DispositivoId int NOT NULL REFERENCES dbo.EvolutVPN_Dispositivo(DispositivoId),
   ExpiraUtc datetime NOT NULL, UsadoUtc datetime NULL, RevogadoUtc datetime NULL
  );
  CREATE TABLE dbo.EvolutVPN_Conexao(
   DispositivoId int PRIMARY KEY REFERENCES dbo.EvolutVPN_Dispositivo(DispositivoId),
   ContatoUtc datetime NULL, HandshakeUtc datetime NULL, LatenciaMs int NULL,
   Recebidos bigint NULL, Enviados bigint NULL, BloqueioAplicado bit NULL
  );
  CREATE TABLE dbo.EvolutVPN_Log(
   LogId bigint IDENTITY PRIMARY KEY, DispositivoId int NOT NULL
    REFERENCES dbo.EvolutVPN_Dispositivo(DispositivoId),
   Usuario nvarchar(150) NOT NULL, Acao nvarchar(60) NOT NULL,
   DataUtc datetime NOT NULL DEFAULT GETUTCDATE()
  );
  CREATE INDEX IX_EvolutVPN_Log ON dbo.EvolutVPN_Log(DispositivoId,LogId);
 END;
 IF NOT EXISTS(SELECT 1 FROM dbo.EvolutVPN_Configuracao WHERE Id=1 AND Versao=1)
 OR (SELECT COUNT(*) FROM sys.tables WHERE schema_id=SCHEMA_ID('dbo') AND name IN
 ('EvolutVPN_Rede','EvolutVPN_Dispositivo','EvolutVPN_EnderecoIP','EvolutVPN_Autorizacao',
 'EvolutVPN_TokenInstalacao','EvolutVPN_Conexao','EvolutVPN_Log'))<>7
    RAISERROR('Esquema EvolutVPN incompleto ou incompatível.',16,1);
 COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
 DECLARE @Erro nvarchar(2048);
 SET @Erro=ERROR_MESSAGE();
 RAISERROR('%s',16,1,@Erro);
END CATCH;
