internal static class CadastroDelivery
{
    internal const string Sql="""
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
        -- Reutiliza o cadastro pelo CPF. Não altera dados pessoais nem crédito do ERP.
        SELECT @id=Codigo, @ok=CASE WHEN TipoCliente='NORMAL' AND Inativo='N'
            AND ISNULL(FisicaJuridica,'F')<>'J'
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
                'DELIVERY','NORMAL','N',0,0,
                'N',GETDATE(),'CLUBE','F','N','',
                '','S',0,'','N','N','N',3,0,0,'',0);
            SELECT @id=Codigo FROM dbo.Cliente WHERE Cpf=@cpf;
            IF @@ROWCOUNT<>1 RAISERROR('Cadastro inconsistente',16,1);
        END
        IF NOT EXISTS(SELECT 1 FROM dbo.Cliente WHERE Codigo=@id AND Cpf IS NOT NULL
                      AND Inativo='N' AND TipoCliente='NORMAL'
                      AND (@n=1 OR (BloqueiaVendaCrediario='S' AND LimiteCredito=0)))
            RAISERROR('Cadastro indisponivel',16,1);
        COMMIT;
        SELECT 'ATIVO',CAST(@n AS bit);
    END TRY
    BEGIN CATCH
        IF XACT_STATE()<>0 ROLLBACK;
        RAISERROR('Cadastro indisponivel',16,1);
    END CATCH
""";
}
