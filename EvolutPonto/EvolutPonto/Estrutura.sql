-- Banco da loja, SQL Server 2008. Somente objetos complementares do Ponto Web.
IF OBJECT_ID('dbo.EP_Terminal','U') IS NULL
CREATE TABLE dbo.EP_Terminal(
 Id uniqueidentifier PRIMARY KEY, Empresa int NOT NULL, Nome nvarchar(60) NOT NULL,
 Usuario int NOT NULL, Criado datetime NOT NULL DEFAULT GETDATE(), Revogado datetime NULL);
IF OBJECT_ID('dbo.EP_Historico','U') IS NULL
BEGIN
 CREATE TABLE dbo.EP_Historico(
 Id bigint IDENTITY PRIMARY KEY, Evento uniqueidentifier NOT NULL UNIQUE,
 Empresa int NOT NULL, Colaborador int NOT NULL, Dia date NOT NULL,
 Instante datetime NOT NULL DEFAULT GETDATE(), UTC datetime NOT NULL DEFAULT GETUTCDATE(),
 Terminal uniqueidentifier NOT NULL, Autor nvarchar(150) NOT NULL,
 Tipo nvarchar(20) NOT NULL, Antes nvarchar(max) NOT NULL, Depois nvarchar(max) NOT NULL,
 Motivo nvarchar(400) NOT NULL, Carga int NULL);
 CREATE INDEX IX_EP_Dia ON dbo.EP_Historico(Empresa,Colaborador,Dia,Id);
END;
IF OBJECT_ID('dbo.EP_Escala','U') IS NULL
 CREATE TABLE dbo.EP_Escala(Empresa int NOT NULL,Colaborador int NOT NULL,Inicio date NOT NULL,
 Minutos varchar(50) NOT NULL, PRIMARY KEY(Empresa,Colaborador,Inicio));
IF OBJECT_ID('dbo.EP_Ocorrencia','U') IS NULL
 CREATE TABLE dbo.EP_Ocorrencia(Empresa int NOT NULL,Colaborador int NOT NULL,Dia date NOT NULL,
 Tipo nvarchar(25) NOT NULL, Motivo nvarchar(400) NOT NULL, PRIMARY KEY(Empresa,Colaborador,Dia));
