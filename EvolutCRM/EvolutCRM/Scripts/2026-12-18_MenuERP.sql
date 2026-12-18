-- Banco do EvolutCRM, SQL Server 2008. Apenas vínculos editoriais.
IF OBJECT_ID(N'dbo.DocumentacaoMenuERP', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DocumentacaoMenuERP (
        CodEmp INT NOT NULL,
        Evento NVARCHAR(200) NOT NULL,
        CodTutorial INT NOT NULL,
        PermissaoReferencia NVARCHAR(200) NOT NULL,
        AlteradoPor NVARCHAR(200) NOT NULL,
        AlteradoEm DATETIME NOT NULL DEFAULT GETDATE(),
        Revisao ROWVERSION NOT NULL,
        CONSTRAINT PK_DocumentacaoMenuERP PRIMARY KEY (CodEmp, Evento)
    )
END
