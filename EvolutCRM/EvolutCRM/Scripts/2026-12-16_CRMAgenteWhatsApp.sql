IF OBJECT_ID(N'dbo.CRMAgenteWhatsApp', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CRMAgenteWhatsApp
    (
        CodEmp INT NOT NULL,
        CodCRMC INT NOT NULL,
        CodInstancia INT NOT NULL,
        CriadoUtc DATETIME NOT NULL DEFAULT GETUTCDATE(),
        Situacao CHAR(1) NOT NULL DEFAULT 'P',
        UltimaEntrada INT NOT NULL DEFAULT 0,
        Perguntas INT NOT NULL DEFAULT 0,
        Etapa NVARCHAR(40) NULL,
        Oferta DATETIME NULL,
        OfertaInstalacao BIT NOT NULL DEFAULT 0,
        Versao ROWVERSION NOT NULL,
        CONSTRAINT PK_CRMAgenteWhatsApp PRIMARY KEY (CodEmp, CodCRMC)
    );
    CREATE INDEX IX_CRMAgenteWhatsApp_Pendencias ON dbo.CRMAgenteWhatsApp (Situacao, CriadoUtc);
END;
GO
