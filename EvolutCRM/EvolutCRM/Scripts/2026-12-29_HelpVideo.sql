-- Biblioteca de vídeos do HELP. Executar na base do Help (Connection). SQL Server 2008.
-- (O próprio HELP cria a tabela sozinho na primeira vez que a tela Vídeos é aberta; este script é só referência.)
IF OBJECT_ID('dbo.HelpVideo', 'U') IS NULL
BEGIN
    CREATE TABLE dbo.HelpVideo (
        Codigo            int IDENTITY(1,1) NOT NULL PRIMARY KEY,
        CodEmp            int            NOT NULL,
        Titulo            nvarchar(200)  NOT NULL,
        Arquivo           nvarchar(300)  NOT NULL,   -- relativo à pasta de vídeos (uploads\videos)
        Miniatura         nvarchar(300)  NULL,
        Mime              varchar(60)    NOT NULL,
        TamanhoBytes      bigint         NOT NULL,
        DuracaoSeg        int            NULL,
        Origem            varchar(10)    NOT NULL,   -- GRAVACAO / TICKET
        CodTicketChamadoC int            NULL,
        CodTicketChamadoD int            NULL,
        CodCliente        int            NULL,
        NomeCliente       nvarchar(150)  NULL,
        Usuario           varchar(50)    NOT NULL,
        DataHora          datetime       NOT NULL,
        Servidor          varchar(60)    NOT NULL,   -- computador onde o arquivo está
        Excluido          bit            NOT NULL CONSTRAINT DF_HelpVideo_Excluido DEFAULT 0,
        ExcluidoPor       varchar(50)    NULL,
        DataExclusao      datetime       NULL
    );
    CREATE INDEX IX_HelpVideo_Lista ON dbo.HelpVideo (CodEmp, Servidor, Excluido, DataHora);
END
