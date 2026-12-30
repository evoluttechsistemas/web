-- Reação do cliente (👍, ❤️...) nas mensagens do WhatsApp.
-- Rodar ANTES de publicar o HELP: as telas de Ticket e Card passam a ler esta coluna.
IF COL_LENGTH('dbo.TicketChamadoD', 'ReacaoCliente') IS NULL
    ALTER TABLE dbo.TicketChamadoD ADD ReacaoCliente NVARCHAR(30) NULL;
GO
IF COL_LENGTH('dbo.CRMAnotacao', 'ReacaoCliente') IS NULL
    ALTER TABLE dbo.CRMAnotacao ADD ReacaoCliente NVARCHAR(30) NULL;
GO
