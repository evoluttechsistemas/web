-- SQL Server 2008. Executar na base do EvolutCRM.
IF OBJECT_ID(N'dbo.UsuarioFotoPerfil', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.UsuarioFotoPerfil
    (
        CodEmp INT NOT NULL,
        CodUsuario INT NOT NULL,
        FotoJpeg VARBINARY(MAX) NOT NULL,
        AtualizadaEm DATETIME NOT NULL,
        CONSTRAINT PK_UsuarioFotoPerfil PRIMARY KEY (CodEmp, CodUsuario),
        CONSTRAINT CK_UsuarioFotoPerfil_Tamanho CHECK (DATALENGTH(FotoJpeg) BETWEEN 4 AND 65536)
    );
END;
GO
