SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.EliEnsino',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.EliEnsino(
  Codigo int IDENTITY PRIMARY KEY, CodEmp int NOT NULL,
  Frase nvarchar(300) COLLATE Latin1_General_CI_AI NOT NULL,
  Destino nvarchar(150) NOT NULL, Resposta nvarchar(400) NOT NULL,
  Ativa bit NOT NULL, AlteradaEm datetime NOT NULL DEFAULT GETDATE(),
  Revisao rowversion NOT NULL,
  CONSTRAINT UQ_EliEnsino UNIQUE(CodEmp,Frase)
 );
 INSERT dbo.EliEnsino(CodEmp,Frase,Destino,Resposta,Ativa) VALUES
 (2,N'quanto eu tinha para receber',N'Receber',N'',1),
 (2,N'quanto falta entrar',N'Aberto',N'',1),
 (2,N'quanto entrou de recebimentos',N'Recebido',N'',1),
 (2,N'qual foi o total vendido',N'Vendas',N'',1);
END;
COMMIT TRANSACTION;
