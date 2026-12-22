-- Executar na base do mercado. SQL Server 2008, via SSMS ou sqlcmd.
IF OBJECT_ID('dbo.EvolutClubeAdesao','U') IS NULL
BEGIN
    CREATE TABLE dbo.EvolutClubeAdesao(
        CodEmp int NOT NULL,
        CodCliente int NOT NULL,
        Ativo char(1) NOT NULL CHECK (Ativo IN ('S','N')),
        DataAdesao datetime NOT NULL DEFAULT GETDATE(),
        VersaoAviso int NOT NULL,
        CONSTRAINT PK_EvolutClubeAdesao PRIMARY KEY(CodEmp,CodCliente)
    );
END
GO
IF OBJECT_ID('dbo.EvolutClubeAtivar','P') IS NULL
    EXEC('CREATE PROCEDURE dbo.EvolutClubeAtivar AS RETURN 1');
GO
ALTER PROCEDURE dbo.EvolutClubeAtivar
    @emp int, @cnpj varchar(14), @instancia nvarchar(128),
    @cpf varchar(14), @nome nvarchar(60), @celular varchar(15)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @id int, @n int, @ok int, @limpo varchar(11);
    SET @limpo=REPLACE(REPLACE(@cpf,'.',''),'-','');
    BEGIN TRY
        BEGIN TRANSACTION;
        IF NOT EXISTS (SELECT 1 FROM dbo.Empresa WITH(HOLDLOCK)
            WHERE Codigo=@emp AND ISNULL(Inativo,'N')='N' AND @@SERVICENAME=@instancia
            AND REPLACE(REPLACE(REPLACE(REPLACE(CNPJ,'.',''),'/',''),'-',''),' ','')=@cnpj)
            RAISERROR('Empresa indisponivel',16,1);

        -- Serializa a criação, inclusive quando a busca ainda não retorna linhas.
        SELECT @id=Codigo, @ok=CASE WHEN TipoCliente='NORMAL' AND Inativo='N'
            AND FisicaJuridica='F' AND BloqueiaVendaCrediario='S'
            AND UPPER(LTRIM(RTRIM(Nome)))=UPPER(@nome)
            AND REPLACE(REPLACE(REPLACE(REPLACE(Celular,'(',''),')',''),'-',''),' ','')=
                REPLACE(REPLACE(REPLACE(REPLACE(@celular,'(',''),')',''),'-',''),' ','')
            THEN 1 ELSE 0 END
        FROM dbo.Cliente WITH(UPDLOCK,HOLDLOCK)
        WHERE REPLACE(REPLACE(REPLACE(REPLACE(Cpf,'.',''),',',''),'-',''),' ','')=@limpo;
        SET @n=@@ROWCOUNT;
        IF @n>1 OR (@n=1 AND @ok=0)
        BEGIN
            ROLLBACK;
            SELECT 'REVISAR';
            RETURN;
        END
        IF @n=0
        BEGIN
            INSERT dbo.Cliente(Cpf,Rg,Nome,Apelido,Endereco,Bairro,Nascimento,Telefone,Celular,Email,
                Observacao,TipoCliente,Inativo,DiaVencimentoPadrao,ValorMensalidade,
                PagouAdiantado,DataHoraUltimaGravacao,UsuarioUltimaGravacao,
                FisicaJuridica,ClienteMensalista,NumeroEndereco,
                CEP,BloqueiaVendaCrediario,LimiteCredito,ComplementoEndereco,EnviaForcaVendas,
                AcrescimoCRD,EmiteBoleto,Nivel,DescontoVenda,QuantidadeComputador,Senha,DiasAlertaRecompra)
            VALUES (@cpf,'',UPPER(@nome),'','','','19000101','',@celular,'',
                'EVOLUTCLUBE','NORMAL','N',0,0,
                'N',GETDATE(),'CLUBE','F','N','',
                '','S',0,'','N','N','N',3,0,0,'',0);
            SELECT @id=Codigo FROM dbo.Cliente WHERE Cpf=@cpf;
            IF @@ROWCOUNT<>1 RAISERROR('Cadastro inconsistente',16,1);
        END
        IF NOT EXISTS(SELECT 1 FROM dbo.Cliente WHERE Codigo=@id AND Cpf IS NOT NULL
                      AND BloqueiaVendaCrediario='S' AND Inativo='N')
            RAISERROR('Cadastro indisponivel',16,1);
        DECLARE @jaAtivo bit;
        SET @jaAtivo=1;
        IF NOT EXISTS(SELECT 1 FROM dbo.EvolutClubeAdesao WITH(UPDLOCK,HOLDLOCK)
                      WHERE CodEmp=@emp AND CodCliente=@id)
        BEGIN
            SET @jaAtivo=0;
            INSERT dbo.EvolutClubeAdesao(CodEmp,CodCliente,Ativo,VersaoAviso) VALUES(@emp,@id,'S',1);
        END
        IF EXISTS(SELECT 1 FROM dbo.EvolutClubeAdesao WHERE CodEmp=@emp AND CodCliente=@id AND Ativo='N')
        BEGIN
            ROLLBACK;
            SELECT 'REVISAR';
            RETURN;
        END
        COMMIT;
        SELECT 'ATIVO' AS Situacao, @jaAtivo AS JaAtivo;
    END TRY
    BEGIN CATCH
        IF XACT_STATE()<>0 ROLLBACK;
        DECLARE @erro nvarchar(2048);
        SET @erro=ERROR_MESSAGE();
        RAISERROR('%s',16,1,@erro);
    END CATCH
END
GO