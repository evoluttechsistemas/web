-- Executar na base do CRM antes de publicar o Monitor de Backup.
-- Compatível com SQL Server 2008.
IF OBJECT_ID(N'dbo.BackupConfirmacaoFtp', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BackupConfirmacaoFtp
    (
        Codigo INT IDENTITY(1, 1) NOT NULL PRIMARY KEY,
        CodEmp INT NOT NULL,
        CodCliente INT NOT NULL,
        DataArquivo DATETIME2(0) NOT NULL,
        HashCaminho BINARY(32) NOT NULL,
        Caminho NVARCHAR(1024) NOT NULL,
        Arquivo NVARCHAR(260) NOT NULL,
        TamanhoBytes BIGINT NOT NULL,
        ConfirmadoPor NVARCHAR(100) NOT NULL,
        ConfirmadoEm DATETIME NOT NULL CONSTRAINT DF_BackupConfirmacaoFtp_ConfirmadoEm DEFAULT GETDATE(),
        CONSTRAINT UQ_BackupConfirmacaoFtp_Arquivo
            UNIQUE (CodEmp, CodCliente, DataArquivo, HashCaminho, TamanhoBytes)
    );
END;
GO
