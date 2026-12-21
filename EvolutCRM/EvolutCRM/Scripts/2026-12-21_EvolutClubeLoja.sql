-- Banco central do Help. Instalação e atualização para SQL Server 2008.
SET XACT_ABORT ON;
BEGIN TRY
    BEGIN TRANSACTION;
    IF OBJECT_ID('dbo.EvolutClubeLoja','U') IS NULL
    BEGIN
        CREATE TABLE dbo.EvolutClubeLoja
        (
            CodEmp int NOT NULL,
            CodCliente int NOT NULL,
            LinkClube varchar(60) NOT NULL,
            Ativo bit NOT NULL,
            EmpresaLoja int NOT NULL,
            CONSTRAINT PK_EvolutClubeLoja PRIMARY KEY (CodEmp,CodCliente),
            CONSTRAINT UQ_EvolutClubeLoja_Link UNIQUE (LinkClube),
            CONSTRAINT CK_EvolutClubeLoja_Codigos CHECK (EmpresaLoja > 0)
        );
    END
    ELSE IF EXISTS (SELECT 1 FROM sys.columns
        WHERE object_id=OBJECT_ID('dbo.EvolutClubeLoja')
          AND name IN ('CidadeLoja','TipoContribuinteLoja') AND is_nullable=0)
    BEGIN
        -- Preserva valores antigos e permite novas lojas sem informação fiscal.
        IF OBJECT_ID('dbo.CK_EvolutClubeLoja_Codigos','C') IS NOT NULL
            EXEC('ALTER TABLE dbo.EvolutClubeLoja DROP CONSTRAINT CK_EvolutClubeLoja_Codigos');
        IF COL_LENGTH('dbo.EvolutClubeLoja','CidadeLoja') IS NOT NULL
            EXEC('ALTER TABLE dbo.EvolutClubeLoja ALTER COLUMN CidadeLoja int NULL');
        IF COL_LENGTH('dbo.EvolutClubeLoja','TipoContribuinteLoja') IS NOT NULL
            EXEC('ALTER TABLE dbo.EvolutClubeLoja ALTER COLUMN TipoContribuinteLoja int NULL');
        EXEC('ALTER TABLE dbo.EvolutClubeLoja ADD CONSTRAINT CK_EvolutClubeLoja_Codigos CHECK (EmpresaLoja > 0)');
    END;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
    DECLARE @erro nvarchar(2048);
    SET @erro=ERROR_MESSAGE();
    RAISERROR('%s',16,1,@erro);
END CATCH;
