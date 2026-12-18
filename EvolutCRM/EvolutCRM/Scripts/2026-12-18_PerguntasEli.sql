-- HELP da EvolutTech. Compatível com SQL Server 2008.
IF OBJECT_ID(N'dbo.EliPerguntaSemResposta', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.EliPerguntaSemResposta
    (
        Codigo int IDENTITY(1,1) NOT NULL PRIMARY KEY,
        CodEmp int NOT NULL,
        Pergunta nvarchar(400) COLLATE Latin1_General_CI_AI NOT NULL,
        Motivo varchar(20) NOT NULL,
        Ocorrencias int NOT NULL DEFAULT (1),
        PrimeiraEm datetime NOT NULL DEFAULT (GETDATE()),
        UltimaEm datetime NOT NULL DEFAULT (GETDATE()),
        ResolvidaEm datetime NULL,
        CONSTRAINT UQ_EliPergunta UNIQUE (CodEmp, Pergunta, Motivo)
    )
END
GO
IF OBJECT_ID(N'dbo.EliRegistrarPergunta', N'P') IS NULL
    EXEC(N'CREATE PROCEDURE dbo.EliRegistrarPergunta AS BEGIN RETURN END')
GO
ALTER PROCEDURE dbo.EliRegistrarPergunta
    @Pergunta nvarchar(400), @Motivo varchar(20)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    SET @Pergunta = LTRIM(RTRIM(@Pergunta));
    IF @Pergunta IS NULL OR LEN(@Pergunta) < 4 OR @Motivo IS NULL
       OR @Motivo NOT IN ('SEM_OPCAO','FILTRO','SEM_VALOR')
       OR @Pergunta LIKE N'%@%' OR @Pergunta LIKE N'%[0-9][0-9][0-9]%'
        RETURN;
    -- A empresa 2 é a central de documentação. Não armazena o cliente de origem.
    BEGIN TRANSACTION;
    UPDATE dbo.EliPerguntaSemResposta WITH (UPDLOCK,HOLDLOCK)
       SET Ocorrencias = Ocorrencias + 1, UltimaEm = GETDATE(), ResolvidaEm = NULL
     WHERE CodEmp = 2 AND Pergunta = @Pergunta AND Motivo = @Motivo;
    IF @@ROWCOUNT = 0
        INSERT INTO dbo.EliPerguntaSemResposta (CodEmp,Pergunta,Motivo)
        VALUES (2,@Pergunta,@Motivo);
    COMMIT TRANSACTION;
END
GO
