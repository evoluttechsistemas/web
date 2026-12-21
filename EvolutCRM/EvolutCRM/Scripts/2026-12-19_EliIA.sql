SET XACT_ABORT ON;
BEGIN TRANSACTION;
-- A cota da EvolutTech vale para todos os clientes ativos do cadastro central.
-- Preserva a antiga tabela individual e os registros históricos de consumo.
IF OBJECT_ID('dbo.EliIaCota','U') IS NULL
 CREATE TABLE dbo.EliIaCota (
  CodEmp int NOT NULL PRIMARY KEY, LimiteMensal int NOT NULL CHECK (LimiteMensal BETWEEN 0 AND 1000000),
  AlteradoEm datetime NOT NULL DEFAULT GETDATE(), Versao rowversion NOT NULL
 );
IF NOT EXISTS(SELECT 1 FROM dbo.EliIaCota WITH(UPDLOCK,HOLDLOCK) WHERE CodEmp=2)
 INSERT dbo.EliIaCota(CodEmp,LimiteMensal) VALUES(2,1000);
IF OBJECT_ID('dbo.EliIaUso','U') IS NULL
CREATE TABLE dbo.EliIaUso (
 Passe uniqueidentifier NOT NULL PRIMARY KEY NONCLUSTERED, Cliente int NOT NULL,
 Criado datetime NOT NULL DEFAULT GETDATE(), Inicio datetime NULL, Tokens int NULL, Situacao varchar(16) NOT NULL DEFAULT 'pendente'
);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.EliIaUso') AND name='IX_EliIaMes')
 CREATE CLUSTERED INDEX IX_EliIaMes ON dbo.EliIaUso(Cliente,Inicio);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.EliIaUso') AND name='IX_EliIaUsoInicio')
 CREATE INDEX IX_EliIaUsoInicio ON dbo.EliIaUso(Inicio) INCLUDE(Tokens,Situacao);
IF OBJECT_ID('dbo.EliIaSolicitar','P') IS NULL
 EXEC('CREATE PROCEDURE dbo.EliIaSolicitar AS RETURN');
COMMIT TRANSACTION;
GO
ALTER PROCEDURE dbo.EliIaSolicitar @Cliente int, @Documento varchar(14)
AS
BEGIN
 SET NOCOUNT ON;
 IF LEN(@Documento) NOT IN (11,14) OR @Documento LIKE '%[^0-9]%' RETURN;
 DECLARE @Id int,@Passe uniqueidentifier;
 SELECT @Id=MIN(C.Codigo) FROM dbo.Cliente C JOIN dbo.EliIaCota A ON A.CodEmp=C.CodEmp
 WHERE C.CodEmp=2 AND C.Inativo='N' AND A.LimiteMensal>0 AND (@Cliente=0 OR C.Codigo=@Cliente)
 AND @Documento IN (REPLACE(REPLACE(REPLACE(REPLACE(C.Cpf,'.',''),'-',''),'/',''),' ',''),
 REPLACE(REPLACE(REPLACE(REPLACE(C.Cnpj,'.',''),'-',''),'/',''),' ',''))
 HAVING COUNT(*)=1;
 IF @Id IS NULL RETURN;
 DELETE TOP(100) FROM dbo.EliIaUso WHERE Cliente=@Id AND Inicio IS NULL AND Criado<DATEADD(MINUTE,-5,GETDATE());
 SET @Passe=CONVERT(uniqueidentifier,CRYPT_GEN_RANDOM(16));
 INSERT dbo.EliIaUso(Passe,Cliente) VALUES(@Passe,@Id);
 SELECT @Passe;
END;
GO
IF OBJECT_ID('dbo.EliIaConsumir','P') IS NULL EXEC('CREATE PROCEDURE dbo.EliIaConsumir AS RETURN');
GO
ALTER PROCEDURE dbo.EliIaConsumir @Passe uniqueidentifier
AS
BEGIN
 SET NOCOUNT ON;
 SET XACT_ABORT ON;
 DECLARE @Id int,@Max int,@Agora datetime,@Mes datetime;
 SELECT @Id=Cliente FROM dbo.EliIaUso WHERE Passe=@Passe AND Inicio IS NULL AND Criado>=DATEADD(SECOND,-60,GETDATE());
 IF @Id IS NULL RETURN;
 BEGIN TRANSACTION;
 -- Uma única trava para todas as empresas impede reservar duas vezes a última vaga.
 SELECT @Max=LimiteMensal FROM dbo.EliIaCota WITH(UPDLOCK,HOLDLOCK) WHERE CodEmp=2;
 SET @Agora=GETDATE();
 SET @Mes=DATEADD(MONTH,DATEDIFF(MONTH,0,@Agora),0);
 IF @Max>0 AND EXISTS(SELECT 1 FROM dbo.Cliente WHERE CodEmp=2 AND Codigo=@Id AND Inativo='N')
 AND (SELECT COUNT(*) FROM dbo.EliIaUso WHERE Inicio>=@Mes AND Inicio<DATEADD(MONTH,1,@Mes))<@Max
 BEGIN
  UPDATE dbo.EliIaUso SET Inicio=@Agora,Situacao='iniciada' WHERE Passe=@Passe AND Cliente=@Id AND Inicio IS NULL
    AND Criado>=DATEADD(SECOND,-60,GETDATE());
  IF @@ROWCOUNT=1 BEGIN COMMIT TRANSACTION; SELECT 1; RETURN; END;
 END;
 COMMIT TRANSACTION;
END;
