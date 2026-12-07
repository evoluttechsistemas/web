-- Executar na base do CRM antes de disponibilizar a fila.
-- Compatível com SQL Server 2008.
IF OBJECT_ID(N'dbo.CRMRecuperacaoLead', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CRMRecuperacaoLead
    (
        CodEmp INT NOT NULL,
        CodCRMC INT NOT NULL,
        DataPerda DATETIME NULL,
        Situacao VARCHAR(16) NOT NULL,
        DataRetorno DATE NULL,
        ProximoPasso NVARCHAR(500) NOT NULL,
        AlteradoPor NVARCHAR(100) NOT NULL,
        AlteradoEm DATETIME NOT NULL,
        Versao ROWVERSION NOT NULL,
        CONSTRAINT PK_CRMRecuperacaoLead PRIMARY KEY (CodEmp, CodCRMC),
        CONSTRAINT CK_CRMRecuperacaoLead_Situacao CHECK
            (Situacao IN ('Pendente', 'Revisar', 'Aguardando', 'Retomar', 'Reaberta', 'Encerrada'))
    );
END;
GO
