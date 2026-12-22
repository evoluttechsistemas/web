using Dapper;
using EvolutTech.Comercial;
using Microsoft.Data.SqlClient;
using System.Data;
using System.Text;
using System.Text.RegularExpressions;

namespace EvolutCRM.Services;

// Cadastro de usuários da loja (banco do cliente, tabelas Usuario e UsuarioPermissao),
// igual à tela de usuários do Comercial desktop. Mesma conexão, autorização e auditoria da tela de parâmetros.
// A senha nunca é lida: em branco mantém a atual.
public sealed partial class EvolutVpnService
{
    public sealed class UsuarioLojaItem
    {
        public int Codigo { get; set; }
        public string Usuario { get; set; } = "";
        public bool Inativo { get; set; }
        public int CodEmp { get; set; }
        public string? Empresa { get; set; }
        public int CodVendedor { get; set; }
        public string? Vendedor { get; set; }
    }
    public sealed class UsuarioLojaDetalhe
    {
        public int Codigo { get; set; }
        public string Usuario { get; set; } = "";
        public bool Inativo { get; set; }
        public int CodEmp { get; set; }
        public int CodVendedor { get; set; }
        public decimal DescVenda { get; set; }
        public decimal DescReceber { get; set; }
        public string? UltimaGravacao { get; set; }
        public bool TemCracha { get; set; }
        public int Faltando { get; set; }
        public List<PermissaoLojaItem> Permissoes { get; set; } = [];
    }
    public sealed class PermissaoLojaItem
    {
        public int Codigo { get; set; }
        public string Tipo { get; set; } = "";
        public string Grupo { get; set; } = "";
        public string Permissao { get; set; } = "";
        public string? Descricao { get; set; }
        public string? Observacao { get; set; }
        public bool Valor { get; set; }
    }
    public sealed class OpcaoLoja
    {
        public int Codigo { get; set; }
        public string Nome { get; set; } = "";
    }
    public sealed record ListaUsuariosLoja(List<UsuarioLojaItem> Usuarios, List<OpcaoLoja> Empresas, List<OpcaoLoja> Vendedores, bool Mais);
    public sealed record EdicaoUsuarioLoja(int Codigo, string Usuario, string? Senha, bool Inativo, int CodEmp, int CodVendedor, decimal DescVenda, decimal DescReceber);
    public sealed record CrachaLoja(string Nome, string Codigo, string Barras);

    private sealed record PermissaoPadrao(string Permissao, string Tipo, string Descricao, string Grupo, string Observacao, bool SoFechamentoPedido);

    // Mesma lista do criaPermisoes() do Comercial desktop
    private static readonly PermissaoPadrao[] PermissoesPadrao =
    [
        new("AlterarFechamentoPedidoCliente","PERMISSAO","ALTERA_FECHAMENTO_PEDIDO_CLIENTE","GERAIS","ALTERA INFOMAÇÕES NO FECHAMENTO DE PEDIDO DE CLIENTE (APLICAÇÃO)",true),
        new("VisualizaPainelInicial","PERMISSAO","VISUALIZA_DASHBOARD","GERAIS","VISUALIZA O DASHBOARD INICIAL COM TODAS AS INFORMAÇÕES FINANCEIRAS DA EMPRESA",false),
        new("PermAlterarUsuario","PERMISSAO","ALTERA_USUARIO","GERAIS","PERMITE CADASTRAR E ALTERAR USUÁRIO NA APLICAÇÃO DE CADASTRO DE USUÁRIOS",false),
        new("PermPainel","PERMISSAO","ACESSO_PAINEL","GERAIS","PERMITE ACESSAR O MÓDULO PAINEL",false),
        new("Consumer","PERMISSAO","ACESSO_CONSUMER","GERAIS","PERMITE ACESSAR O MÓDULO CONSUMER",false),
        new("AcessoCRM","PERMISSAO","ACESSO_CRM","GERAIS","PERMITE ACESSAR O MÓDULO CRM",false),
        new("PermConsultaCliente","PERMISSAO","CONSULTA_CLIENTE","GERAIS","PERMITE ACESSAR O MÓDULO CONSULTA DE CLIENTE",false),
        new("PermAcertarEstoque","PERMISSAO","ACERTAR_ESTOQUE","ESTOQUE","PERMITE ACERTAR ESTOQUE DE FORMA MANUAL",false),
        new("PermiteCancelarEntradaMercadoria","PERMISSAO","CANCELA_ENTRADA_MERCADORIA","ESTOQUE","PERMITE CANCELAR ENTRADA DE MERCADORIA",false),
        new("AplicarCashback","PERMISSAO","APLICA_CASHBACK","FINANCEIRO","PERMITE APLICAR CASHBACK PARA DAR DESCONTO NA VENDA",false),
        new("PermBaixarReceber","PERMISSAO","BAIXAR_RECEBER","FINANCEIRO","PERMITE BAIXAR CONTAS A RECEBER NA TELA DE BAIXA",false),
        new("PermEstornarBaixa","PERMISSAO","ESTORNA_BAIXA","FINANCEIRO","PERMITE ESTORNAR A BAIXA RECEBER REALIZADA",false),
        new("PermBaixarCartao","PERMISSAO","BAIXAR_CARTAO","FINANCEIRO","PERMITE BAIXAR CARTÃO (REALIZAR A CONCILIAÇÃO DOS CARTÕES)",false),
        new("PermLiberarMovimentacaoForaPrazo","PERMISSAO","LIBERA_MOVIMENTACAO_BANCARIA_FORA_PRAZO","FINANCEIRO","PERMITE LIBERAR MOVIMENTAÇÃO BANCÁRIA REALIZADA FORA DO PRAZO INFORMADO NO PD DIAS_BLOQUEIA_ALTERACAO_MOVIMENTACAO_BANCARIA",false),
        new("PermiteExcluirReceber","PERMISSAO","EXCLUIR_RECEBER","FINANCEIRO","PERMITE EXCLUIR CONTAS A RECEBER",false),
        new("PermAbrirFecharCaixa","PERMISSAO","ABRIR_CAIXA","VENDAS","PERMITE ABRIR O CAIXA",false),
        new("PermLiberarDivergenciaPeso","PERMISSAO","LIBERA_DIVERGENCIA_PESO_CONFERENCIA","VENDAS","PERMITE LIBERAR A VENDA QUANDO O PESO CONFERIDO NO PDV ESTIVER DIVERGENTE",false),
        new("permFecharCaixa","PERMISSAO","FECHAR_CAIXA","VENDAS","PERMITE FECHAR O CAIXA",false),
        new("PermDescontoVenda","PERMISSAO","DESCONTO_VENDA","VENDAS","PERMITE CONCEDER DESCONTO",false),
        new("PermCancelarVenda","PERMISSAO","CANCELAR_VENDA","VENDAS","PERMITE CANCELAR (EXCLUIR) DEFINITIVAMENTE UMA VENDA",false),
        new("PermCancelarIten","PERMISSAO","CANCELA_ITEM","VENDAS","PERMITE CANCELAR ITENS EM UMA VENDA",false),
        new("AbrirGaveta","PERMISSAO","ABRIR_GAVETA","VENDAS","PERMITE ABRIR GAVETA DE DINHEIRO",false),
        new("LiberaCriticaVenda","PERMISSAO","LIBERA_CRITICA","VENDAS","PERMITE LIBERAR CRÍTICA DE VENDAS",false),
        new("LiberaInadiplencia","PERMISSAO","LIBERA_INADIPLENCIA","VENDAS","PERMITE LIBERAR INADIPLÊNCIA QUANDO O CLIENTE ESTÁ DEVENDO",false),
        new("VisualizaCustoMargemVenda","PERMISSAO","VISUALIZAR_CUSTO","VENDAS","PERMITE VISUALIZAR O CUSTO DO PRODUTO NA TELA DE VENDAS",false),
        new("ReimprimirVendas","PERMISSAO","REIMPRIMIR_VENDAS","VENDAS","PERMITE REIMPRIMIR VENDAS NA APLICAÇÃO DE BUSCA DE VENDAS",false),
        new("permTrocaPDV","PERMISSAO","TROCA_MERCADORIA","VENDAS","PERMITE CRIAR TROCA DE MERCADORIA",false),
        new("permAcrescimoVenda","PERMISSAO","ACRESCIMO_VENDA","VENDAS","PERMITE INSERIR VALOR DE ACRÉSCIMO NA VENDA",false),
        new("PermLiberacaoVasilhame","PERMISSAO","LIBERA_VASILHAME","VENDAS","PERMITE LIBERAR VASILHAME NO PDV PELO USUARIO E SENHA",false),
        new("PermRetiradaCaixa","PERMISSAO","RETIRADA_CAIXA","VENDAS","PERMITE REALIZAR RETIRADA (SANGRIA) DO CAIXA",false),
        new("LiberaCadastroCrediario","PERMISSAO","BLOQUEIO_CREDIARIO","CLIENTE","PERMITE ALTERAR A OPÇÃO DE BLOQUEIA VENDA CREDIÁRIO NO CADASTRO DE CLIENTE",false),
        new("AcessoAdministracaoPonto","PERMISSAO","ADMINISTRACAO_PONTO","PONTO","ACESSO AO PAINEL DE ADMINISTRAÇÃO DO PONTO",false),
        new("PermTransferirMesa","PERMISSAO","TRANFERIR_MESA","CONSUMER","PERMITE TRANSFERIR MESA NO CONSUMER",false),
        new("PermExcluirMesa","PERMISSAO","EXCLUIR_MESA","CONSUMER","PERMITE EXCLUIR MESA NO CONSUMER",false),
        new("PermReabrirComanda","PERMISSAO","REABRIR_COMANDA","CONSUMER","PERMITE REABRIR UMA COMANDA / MESA PARA AJUSTE",false),
        new("PermReabrirOS","PERMISSAO","REABRIR_OS","ORDEM_SERVICO","PERMITE REABRIR UMA ORDEM DER SERVIÇO QUE JÁ FOI FECHADA",false),
        new("cliente","MODULO","CLIENTE","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE CLIENTES",false),
        new("Produtos","MODULO","PRODUTOS","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE PRODUTOS",false),
        new("Fornecedor","MODULO","FORNECEDOR","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE FORNECEDORES",false),
        new("Cartao","MODULO","CARTÃO","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE CARTÕES",false),
        new("usu","MODULO","USUÁRIO","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE USUÁRIOS",false),
        new("Vendedor","MODULO","VENDEDOR","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE VENDEDORES",false),
        new("Cidade","MODULO","CIDADE","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE CIDADES",false),
        new("CargaBalanca","MODULO","CARGA_BALANCA","CADASTROS","ACESSAR APLICAÇÃO PARA ENVIO DE CARGA PARA AS BALANÇAS",false),
        new("CadastroServico","MODULO","SERVICO","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE SERVIÇOS",false),
        new("PIX","MODULO","PIX","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE PIX",false),
        new("Transportadora","MODULO","TRANSPORTADORA","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE TRANSPORTADORAS",false),
        new("CadCentroCusto","MODULO","CENTRO_DE_CUSTOS","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE CENTRO DE CUSTOS",false),
        new("CadPlanoContas","MODULO","PLANO_DE_CONTAS","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE PLANO DE CONTAS",false),
        new("RelatorioCadastros","MODULO","RELATORIOS","CADASTROS","ACESSAR APLICAÇÃO DE RELATÓRIOS DE CADASTROS",false),
        new("CadastroCritica","MODULO","CRITICA","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE CRÍTICA DE VENDAS",false),
        new("BoletoBancario","MODULO","BOLETO_BANCARIO","CADASTROS","ACESSAR APLICAÇÃO DE DE CADASTRO DE BOLETOS BANCÁRIOS",false),
        new("EnvioRelatorio","MODULO","ENVIO_RELATORIOS","CADASTROS","ACESSAR APLICAÇÃO PARA ENVIO DE RELATÓRIOS",false),
        new("PontoImpressao","MODULO","PONTO_IMPRESSAO","CADASTROS","ACESSAR APLICAÇÃO DE PONTO DE IMPRESSÃO PARA PRODUÇÃO",false),
        new("Vasilhame","MODULO","VASILHAME","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE VASILHAMES",false),
        new("Feriado","MODULO","FERIADO","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE FERIADOS",false),
        new("AgenteVendedor","MODULO","AGENTE_VENDEDOR","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE AGENTE VENDEDOR",false),
        new("MovimentacaoEstoque","MODULO","MODULO","CADASTROS","ACESSAR APLICAÇÃO DE CADASTRO DE MOVIMENTAÇÃO DE ESTOQUE",false),
        new("ContaPagar","MODULO","CONTAS_PAGAR","FINANCEIRO","ACESSAR APLICAÇÃO DE CONTAS A PAGAR",false),
        new("LancamentoRapidoContaPagar","MODULO","LANCAMENTO_RAPIDO_CONTAS_PAGAR","FINANCEIRO","ACESSAR APLICAÇÃO DE LANÇAMENTO RÁPIDO DE CONTAS A PAGAR",false),
        new("ListarContaPagar","MODULO","LISTAR_CONTAS_PAGAR","FINANCEIRO","ACESSAR APLICAÇÃO DE LISTAR CONTAS A PAGAR",false),
        new("BaixaPagar","MODULO","BAIXAR_PAGAR","FINANCEIRO","ACESSAR APLICAÇÃO DE BAIXA DE CONTAS A PAGAR",false),
        new("RelatorioPagar","MODULO","RELATORIOS_PAGAR","FINANCEIRO","ACESSAR OS RELATÓRIOS DE CONTAS A PAGAR",false),
        new("ContaReceber","MODULO","CONTAS_RECEBER","FINANCEIRO","ACESSAR APLICAÇÃO DE CONTAS A RECEBER",false),
        new("LancamentoRapidoContaReceber","MODULO","LANCAMENTO_RAPIDO_CONTAS_RECEBER","FINANCEIRO","ACESSAR APLICAÇÃO DE LANÇAMENTO RÁPIDO DE CONTAS A RECEBER",false),
        new("BaixaReceber","MODULO","BAIXA_RECEBER","FINANCEIRO","ACESSAR APLICAÇÃO DE BAIXA A RECEBER",false),
        new("EstornoBaixa","MODULO","ESTORNO_BAIXA","FINANCEIRO","ACESSAR APLICAÇÃO DE ESTORNO DE BAIXA A RECEBER",false),
        new("BaixaCartao","MODULO","BAIXA_CARTAO","FINANCEIRO","ACESSAR APLICAÇÃO DE BAIXA DE CARTÕES",false),
        new("DepositoCheque","MODULO","DEPOSITO_CHEQUE","FINANCEIRO","ACESSAR APLICAÇÃO DE DEPÓSITO DE CHEQUES",false),
        new("Boleto","MODULO","BOLETO","FINANCEIRO","ACESSAR APLICAÇÃO DE BOLETOS",false),
        new("RelatorioReceber","MODULO","RELATORIO_RECEBER","FINANCEIRO","ACESSAR OS RELATÓRIOS DE CONTAS A RECEBER",false),
        new("TipoConta","MODULO","TIPO_CONTA","FINANCEIRO","ACESSAR APLICAÇÃO DE CADASTRO DE TIPO CONTA",false),
        new("ControleMensalista","MODULO","CONTROLE_MENSALISTAS","FINANCEIRO","ACESSAR APLICAÇÃO DE CONTROLE DE MENSALISTAS",false),
        new("Cashback","MODULO","CASHBACK","FINANCEIRO","ACESSAR APLICAÇÃO DE CONTROLE DE CASHBACK",false),
        new("Comissao","MODULO","COMISSAO","FINANCEIRO","ACESSAR APLICAÇÃO DE CONTROLE DE COMISSÕES",false),
        new("Cobranca","MODULO","COBRANCA","FINANCEIRO","ACESSAR APLICAÇÃO DE COBRANÇA",false),
        new("NFE","MODULO","NFE","FISCAL","ACESSAR APLICAÇÃO DE NOTA FISCAL",false),
        new("SAT","MODULO","SAT","FISCAL","ACESSAR APLICAÇÃO DE SAT",false),
        new("NCM","MODULO","NCM","FISCAL","ACESSAR CADASTRO DE NCM",false),
        new("CFOP","MODULO","CFOP","FISCAL","ACESSAR ACADASTRO DE CFOP",false),
        new("Tributacao","MODULO","TRIBUTACAO","FISCAL","ACESSAR CADASTRO DE TRIBUTAÇÃO",false),
        new("TipoNotaFiscal","MODULO","TIPO_NOTA_FISCAL","FISCAL","ACESSAR APLICAÇÃO DE CADASTRO DE TIPO DE NOTA FISCAL",false),
        new("TipoContribuinte","MODULO","TIPO_CONTRIBUINTE","FISCAL","ACESSAR APLICAÇÃO DE CADASTRO DE TIPO DE CONTRIBUINTE",false),
        new("ExportarXML","MODULO","EXPORTAR_XML","FISCAL","ACESSAR APLICAÇÃO DE EXPORTAÇÃO DE XML",false),
        new("RelatoriosFiscais","MODULO","RELATORIOS_FISCAIS","FISCAL","ACESSAR APLICAÇÃO DE RELATÓRIOS FISCAIS",false),
        new("ManifestoDestinatario","MODULO","MANIFESTO_DESTINATARIO","FISCAL","ACESSAR APLICAÇÃO DE MANIFESTO DO DESTINATÁRIO",false),
        new("ExportaXMLFornecedor","MODULO","EXPORTAR_XML_FORNECEDOR","FISCAL","ACESSAR APLICAÇÃO PARA EXPORTAR XML DE FORNECEDOR",false),
        new("MDFe","MODULO","MDFE","FISCAL","ACESSAR APLICAÇÃO DE MDFE",false),
        new("PDV","MODULO","PDV","VENDER","ACESSAR APLICAÇÃO DE PDV",false),
        new("Vendas","MODULO","VENDAS","VENDER","ACESSAR APLICAÇÃO DE VENDAS",false),
        new("Condicional","MODULO","CONDICIONAL","VENDER","ACESSAR APLICAÇÃO DE CONDICIONAL",false),
        new("Orcamento","MODULO","ORÇAMENTO","VENDER","ACESSAR APLICAÇÃO DE ORÇAMENTO",false),
        new("RelatorioVendas","MODULO","RELATORIOS_VENDAS","VENDER","ACESSAR APLICAÇÃO DE RELATÓRIOS DE VENDAS",false),
        new("Caixa","MODULO","CAIXA","VENDER","ACESSAR APLICAÇÃO DE ACESSO AOS CAIXAS",false),
        new("OrdemServico","MODULO","ORDEM_SERVICO","VENDER","ACESSAR APLICAÇÃO DE ORDEM DE SERVIÇO",false),
        new("CriarNFEVendas","MODULO","FATURAMENTO","VENDER","ACESSAR APLICAÇÃO DE FATURAMENTO",false),
        new("Devolucao","MODULO","DEVOLUCAO","VENDER","ACESSAR APLICAÇÃO DE DEVOLUÇÃO",false),
        new("Troca","MODULO","TROCA","VENDER","ACESSAR APLICAÇÃO DE TROCA",false),
        new("FechamentoVendas","MODULO","FECHAMENTO_VENDAS","VENDER","ACESSAR APLICAÇÃO DE FECHAMENTO DE VENDAS",false),
        new("Convenio","MODULO","CONVENIO","VENDER","ACESSAR APLICAÇÃO DE CONVÊNIO",false),
        new("GerarVendas","MODULO","GERAR_VENDAS","VENDER","ACESSAR APLICAÇÃO DE PARA GERAÇÃO DE VENDAS EM VÁRIAS QUANTIDADES",false),
        new("RelatorioOrdemServico","MODULO","RELATORIOS_ORDEM_SERVICO","VENDER","ACESSAR APLICAÇÃO DE RELATÓRIOS DE ORDEM DE SERVIÇOS",false),
        new("ControleVasilhame","MODULO","CONTROLE_VASILHAME","VENDER","ACESSAR APLICAÇÃO PARA CONTROLE DE VASILHAMES",false),
        new("IntegracaoVendas","MODULO","INTEGRACAO_VENDAS","VENDER","ACESSAR APLICAÇÃO DE INTEGRAÇÃO DE VENDAS",false),
        new("Ticket","MODULO","TICKET","VENDER","ACESSAR APLICAÇÃO DE TICKET",false),
        new("EntradaMercadoria","MODULO","ENTRADA_MERCADORIA","ESTOQUE","ACESSAR APLICAÇÃO DE ENTRADA DE MERCADORIA",false),
        new("ConsultaEstoque","MODULO","CONSULTA_ESTOQUE","ESTOQUE","ACESSAR APLICAÇÃO DE CONSULTA ESTOQUE",false),
        new("AcertoEstoque","MODULO","ACERTO_ESTOQUE","ESTOQUE","ACESSAR APLICAÇÃO DE ACERTO DE ESTOQUE",false),
        new("EmissaoEtiqueta","MODULO","EMISSAO_ETIQUETA","ESTOQUE","ACESSAR APLICAÇÃO DE EMISSÃO DE ETIQUETA",false),
        new("RelatorioEstoque","MODULO","RELATORIOS","ESTOQUE","ACESSAR APLICAÇÃO DE RELATÓRIOS DE ESTOQUE",false),
        new("Inventario","MODULO","INVENTARIO","ESTOQUE","ACESSAR APLICAÇÃO DE INVENTÁRIO, MUITO CUIDADO COM ESSA OPÇÃO",false),
        new("Compras","MODULO","COMPRAS","ESTOQUE","ACESSAR APLICAÇÃO DE COMPRAS",false),
        new("Cotacao","MODULO","COTACAO","ESTOQUE","ACESSAR APLICAÇÃO DE COTAÇÃO",false),
        new("Perdas","MODULO","PERDAS","ESTOQUE","ACESSAR APLICAÇÃO DE CONTROLE DE PERDAS",false),
        new("Receita","MODULO","RECEITA","ESTOQUE","ACESSAR APLICAÇÃO DE RECEITAS",false),
        new("MovEstoque","MODULO","MOVIMENTACAO_ESTOQUE","ESTOQUE","ACESSAR APLICAÇÕES RELACIONADOS A MOVIMENTAÇÃO DE ESTOQUE",false),
        new("TransfProduto","MODULO","TRANSFERENCIA_PRODUTO","ESTOQUE","ACESSAR APLICAÇÕES RELACIONADOS TRANSFERÊNCIA DE PRODUTOS",false),
        new("DesmembramentoProduto","MODULO","DESMEMBRAMENTO_PRODUTO","ESTOQUE","ACESSAR APLICAÇÕES RELACIONADOS DESMEMBRAMENTO DE PRODUTOS",false),
        new("ValidadeProduto","MODULO","VALIDADE_DO_PRODUTO","ESTOQUE","ACESSAR APLICAÇÕES RELACIONADOS A VALIDADE DE PRODUTOS",false),
        new("CadastroConta","MODULO","CADASTRO_CONTA","BANCOS","ACESSAR APLICAÇÃO DE CADASTRO DE CONTAS BANCÁRIAS",false),
        new("MovimentacaoBancaria","MODULO","MOVIMENTACAO_BANCARIA","BANCOS","ACESSAR APLICAÇÃO DE MOVIMENTAÇÕES BANCÁRIAS",false),
        new("Operacoes","MODULO","OPERACOES","BANCOS","ACESSAR APLICAÇÃO DE CADASTRO DE OPERAÇÕES",false),
        new("RelatorioBancario","MODULO","RELATORIOS","BANCOS","ACESSAR APLICAÇÃO DE RELATÓRIOS",false),
        new("Logs","MODULO","LOGS","CONFIGURACAO","ACESSAR APLICAÇÃO DE LOGS",false),
        new("Backupp","MODULO","BACKUP","CONFIGURACAO","ACESSAR APLICAÇÃO DE BACKUP",false),
        new("FechamentoPedidoCliente","MODULO","FECHAMENTO PEDIDO CLIENTE","CONFIGURACAO","ACESSAR APLICAÇÃO DE FECHAMENTO DE PEDIDO DE CLIENTES",false),
        new("ControlePagamento","MODULO","CONTROLE DE PAGAMENTO","CONFIGURACAO","ACESSAR APLICAÇÃO DE CONTROLE DE PAGAMENTO",false),
        new("ControleTransporte","MODULO","CONTROLE DE TRANSPORTE","CONFIGURACAO","ACESSAR APLICAÇÃO DE CONTROLE DE TRANSPORTE",false),
        new("Promocao","MODULO","PROMOCAO","PRECIFICACAO","ACESSAR APLICAÇÃO DE PROMOÇÕES",false),
        new("Precificacao","MODULO","PRECIFICAÇÃO","PRECIFICACAO","ACESSAR APLICAÇÃO DE PRECIFICAÇÕES",false),
        new("PrecoClienteClube","MODULO","PREÇO CLIENTE CLUBE","PRECIFICACAO","ACESSAR APLICAÇÃO DE PREÇO CLIENTE CLUBE",false),
        new("DescontoProgressivo","MODULO","DESCONTO_PROGRESSIVO","PRECIFICACAO","ACESSAR APLICAÇÃO DE CRIAÇÃO E EDIÇÃO DE DESCONTO PROGRESSIVO",false),
    ];

    private static readonly Regex NomeUsuarioValido = new("^[A-Z0-9._-]{1,15}$", RegexOptions.CultureInvariant);

    // ── Leitura ───────────────────────────────────────────────
    internal Task<ListaUsuariosLoja> ListarUsuariosLoja(Catalogo c, string busca, CancellationToken ct)
    {
        busca = (busca ?? "").Trim();
        if (busca.Length > 50) throw new Aviso("Confira a busca.");
        return OperarUsuarios<ListaUsuariosLoja>(c, false, $"listar|{busca}", "", async (db, tx) =>
        {
            const string sql = """
                SELECT TOP (301) CONVERT(int,u.Codigo) Codigo, ISNULL(u.Usuario,'') Usuario,
                       CONVERT(bit,CASE WHEN u.Inativo='S' THEN 1 ELSE 0 END) Inativo,
                       CONVERT(int,ISNULL(u.CodEmp,0)) CodEmp, e.Fantasia Empresa,
                       CONVERT(int,ISNULL(u.CodVendedor,0)) CodVendedor, v.Nome Vendedor
                FROM dbo.Usuario u
                LEFT JOIN dbo.Empresa e ON e.Codigo=u.CodEmp
                LEFT JOIN dbo.Vendedor v ON v.Codigo=u.CodVendedor
                WHERE @busca=N'' OR u.Usuario LIKE N'%'+@busca+N'%' OR CONVERT(varchar(12),u.Codigo)=@busca
                ORDER BY CASE WHEN u.Inativo='S' THEN 1 ELSE 0 END, u.Usuario;
                SELECT TOP (200) CONVERT(int,Codigo) Codigo, ISNULL(NULLIF(LTRIM(RTRIM(Fantasia)),''),ISNULL(Razao,'')) Nome FROM dbo.Empresa ORDER BY Codigo;
                SELECT TOP (500) CONVERT(int,Codigo) Codigo, ISNULL(Nome,'') Nome FROM dbo.Vendedor WHERE ISNULL(Inativo,'N')<>'S' ORDER BY Nome;
                """;
            using var r = await db.QueryMultipleAsync(new CommandDefinition(sql, new { busca }, tx, 15, cancellationToken: ct));
            var usuarios = (await r.ReadAsync<UsuarioLojaItem>()).ToList();
            var empresas = (await r.ReadAsync<OpcaoLoja>()).ToList();
            var vendedores = (await r.ReadAsync<OpcaoLoja>()).ToList();
            bool mais = usuarios.Count > 300;
            if (mais) usuarios.RemoveAt(usuarios.Count - 1);
            return (new ListaUsuariosLoja(usuarios, empresas, vendedores, mais), usuarios.Count);
        }, ct);
    }

    // Abre o usuário. Com permissão de alteração, cria as permissões que faltam (igual o desktop faz ao buscar)
    internal Task<UsuarioLojaDetalhe> AbrirUsuarioLoja(Catalogo c, int codigo, CancellationToken ct)
    {
        if (codigo <= 0) throw new Aviso("Usuário inválido.");
        return AbrirUsuarioLojaAsync(c, codigo, ct);
    }

    private async Task<UsuarioLojaDetalhe> AbrirUsuarioLojaAsync(Catalogo c, int codigo, CancellationToken ct)
    {
        var u = await OperarUsuarios<UsuarioLojaDetalhe>(c, false, $"abrir|{codigo}", "", async (db, tx) =>
        {
            var col = await ColunasUsuario(db, tx, ct);
            var lido = await LerUsuario(db, tx, codigo, col, ct);
            lido.Faltando = await db.ExecuteScalarAsync<int>(new CommandDefinition(SqlPermissoesFaltando("SELECT COUNT(1) FROM todas t", col), new { codUsuario = codigo, por = "" }, tx, 15, cancellationToken: ct));
            return (lido, 1);
        }, ct);
        // Igual o desktop ao buscar o usuário: cria as permissões que faltam (só quando falta alguma)
        if (u.Faltando > 0 && c.Permissoes.Alterar)
        {
            await OperarUsuarios<int>(c, true, $"completar|{codigo}", $"{u.Faltando} permissão(ões) criada(s) para o usuário {codigo} pelo HELP", async (db, tx) =>
            {
                var col = await ColunasUsuario(db, tx, ct);
                int n = await CompletarPermissoes(db, tx, codigo, c.Destino, col, ct);
                return (n, n);
            }, ct);
            u = await OperarUsuarios<UsuarioLojaDetalhe>(c, false, $"abrir|{codigo}", "", async (db, tx) =>
                (await LerUsuario(db, tx, codigo, await ColunasUsuario(db, tx, ct), ct), 1), ct);
        }
        return u;
    }

    private static async Task<UsuarioLojaDetalhe> LerUsuario(SqlConnection db, SqlTransaction? tx, int codigo, ColunasLoja col, CancellationToken ct)
    {
        var sql = $"""
            SELECT CONVERT(int,Codigo) Codigo, ISNULL(Usuario,'') Usuario, CONVERT(bit,CASE WHEN Inativo='S' THEN 1 ELSE 0 END) Inativo,
                   CONVERT(int,ISNULL(CodEmp,0)) CodEmp, CONVERT(int,ISNULL(CodVendedor,0)) CodVendedor,
                   {(col.DescVenda ? "CONVERT(decimal(9,2),ISNULL(PercentualDescontoVenda,0))" : "CONVERT(decimal(9,2),0)")} DescVenda,
                   {(col.DescReceber ? "CONVERT(decimal(9,2),ISNULL(PercentualDescontoBaixaReceber,0))" : "CONVERT(decimal(9,2),0)")} DescReceber,
                   {(col.GravacaoUsuario ? "LTRIM(ISNULL(UsuarioUltimaGravacao,'')+' '+ISNULL(CONVERT(varchar(10),DataHoraUltimaGravacao,103)+' '+CONVERT(varchar(5),DataHoraUltimaGravacao,108),''))" : "CONVERT(varchar(1),NULL)")} UltimaGravacao,
                   {(col.Cracha ? "CONVERT(bit,CASE WHEN ISNULL(CodigoCracha,'')='' THEN 0 ELSE 1 END)" : "CONVERT(bit,0)")} TemCracha
            FROM dbo.Usuario WHERE Codigo=@codigo;
            SELECT TOP (1000) CONVERT(int,Codigo) Codigo, ISNULL(Tipo,'') Tipo, ISNULL(Grupo,'') Grupo, ISNULL(Permissao,'') Permissao,
                   Descricao, Observacao, CONVERT(bit,CASE WHEN Valor='S' THEN 1 ELSE 0 END) Valor
            FROM dbo.UsuarioPermissao WHERE CodUsuario=@codigo
            ORDER BY Tipo, Grupo, Descricao, Permissao;
            """;
        using var r = await db.QueryMultipleAsync(new CommandDefinition(sql, new { codigo }, tx, 15, cancellationToken: ct));
        var u = await r.ReadSingleOrDefaultAsync<UsuarioLojaDetalhe>() ?? throw new Aviso("Usuário não encontrado na loja.");
        u.Permissoes = (await r.ReadAsync<PermissaoLojaItem>()).ToList();
        return u;
    }

    // ── Gravação ──────────────────────────────────────────────
    internal Task<int> SalvarUsuarioLoja(Catalogo c, EdicaoUsuarioLoja e, CancellationToken ct)
    {
        var nome = (e.Usuario ?? "").Trim().ToUpperInvariant();
        var senha = string.IsNullOrEmpty(e.Senha) ? null : e.Senha.Trim().ToUpperInvariant();
        bool novo = e.Codigo <= 0;
        if (novo)
        {
            if (!NomeUsuarioValido.IsMatch(nome)) throw new Aviso("Usuário: até 15 letras ou números, sem espaço.");
            if (nome == "EVOLUT") throw new Aviso("Não é permitido cadastrar o usuário EVOLUT, ele é usado pelo suporte.");
            if (senha == null) throw new Aviso("Informe a senha do novo usuário.");
        }
        if (senha != null && (senha.Length > 30 || senha.Any(char.IsControl))) throw new Aviso("Senha: até 30 caracteres.");
        if (e.DescVenda is < 0 or > 100 || e.DescReceber is < 0 or > 100) throw new Aviso("Os percentuais de desconto vão de 0 a 100.");
        if (e.CodEmp < 0 || e.CodVendedor < 0) throw new Aviso("Confira a empresa e o vendedor.");

        // A senha não entra no registro da auditoria
        var resumo = $"salvar|{e.Codigo}|{nome}|{(senha != null ? "senha alterada" : "senha mantida")}|{e.Inativo}|{e.CodEmp}|{e.CodVendedor}|{e.DescVenda}|{e.DescReceber}";
        return OperarUsuarios<int>(c, true, resumo, novo ? $"Cadastro do usuário {nome} pelo HELP" : $"Alteração do usuário {e.Codigo} pelo HELP", async (db, tx) =>
        {
            var col = await ColunasUsuario(db, tx, ct);
            var por = Por(c.Destino);
            if (e.CodEmp > 0 && await db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(1) FROM dbo.Empresa WHERE Codigo=@CodEmp", new { e.CodEmp }, tx, 8, cancellationToken: ct)) != 1)
                throw new Aviso("Empresa não encontrada na loja.");
            if (e.CodVendedor > 0 && await db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(1) FROM dbo.Vendedor WHERE Codigo=@CodVendedor", new { e.CodVendedor }, tx, 8, cancellationToken: ct)) != 1)
                throw new Aviso("Vendedor não encontrado na loja.");

            var extras = new StringBuilder();
            var valores = new StringBuilder();
            if (col.DescVenda) { extras.Append(",PercentualDescontoVenda"); valores.Append(",@DescVenda"); }
            if (col.DescReceber) { extras.Append(",PercentualDescontoBaixaReceber"); valores.Append(",@DescReceber"); }
            if (col.GravacaoUsuario) { extras.Append(",DataHoraUltimaGravacao,UsuarioUltimaGravacao"); valores.Append(",GETDATE(),LEFT(@por,50)"); }
            var p = new { nome, senha, Inativo = e.Inativo ? "S" : "N", e.CodEmp, e.CodVendedor, e.DescVenda, e.DescReceber, por, e.Codigo };

            int codigo;
            if (novo)
            {
                if (await db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(1) FROM dbo.Usuario WITH (UPDLOCK,HOLDLOCK) WHERE Usuario=@nome", p, tx, 8, cancellationToken: ct)) > 0)
                    throw new Aviso("Usuário já existe, verifique.");
                codigo = await db.ExecuteScalarAsync<int>(new CommandDefinition($"""
                    INSERT dbo.Usuario(Usuario,Senha,Inativo,CodEmp,CodVendedor{extras})
                    VALUES(@nome,@senha,@Inativo,@CodEmp,@CodVendedor{valores});
                    SELECT CONVERT(int,SCOPE_IDENTITY());
                    """, p, tx, 8, cancellationToken: ct));
                if (codigo <= 0) throw new Aviso("O banco da loja não devolveu o código do usuário.");
            }
            else
            {
                var atual = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition("SELECT ISNULL(Usuario,'') FROM dbo.Usuario WITH (UPDLOCK) WHERE Codigo=@Codigo", p, tx, 8, cancellationToken: ct))
                    ?? throw new Aviso("Usuário não encontrado na loja.");
                if (atual.Trim().Equals("EVOLUT", StringComparison.OrdinalIgnoreCase) && (senha != null || e.Inativo))
                    throw new Aviso("O usuário EVOLUT é usado pelo suporte: a senha e a situação dele não podem ser alteradas por aqui.");
                var sets = new StringBuilder("Inativo=@Inativo,CodEmp=@CodEmp,CodVendedor=@CodVendedor");
                if (senha != null) sets.Append(",Senha=@senha");
                if (col.DescVenda) sets.Append(",PercentualDescontoVenda=@DescVenda");
                if (col.DescReceber) sets.Append(",PercentualDescontoBaixaReceber=@DescReceber");
                if (col.GravacaoUsuario) sets.Append(",DataHoraUltimaGravacao=GETDATE(),UsuarioUltimaGravacao=LEFT(@por,50)");
                int n = await db.ExecuteAsync(new CommandDefinition($"UPDATE dbo.Usuario SET {sets} WHERE Codigo=@Codigo", p, tx, 8, cancellationToken: ct));
                if (n != 1) throw new Aviso("Quantidade inesperada de registros. Alteração cancelada.");
                codigo = e.Codigo;
            }
            await CompletarPermissoes(db, tx, codigo, c.Destino, col, ct);
            return (codigo, 1);
        }, ct);
    }

    // Marca/desmarca uma ou várias permissões do usuário (todas do mesmo usuário)
    internal Task<int> MarcarPermissoesLoja(Catalogo c, int codUsuario, IReadOnlyCollection<int> codigos, bool valor, CancellationToken ct)
    {
        if (codUsuario <= 0 || codigos.Count is 0 or > 1000 || codigos.Any(x => x <= 0)) throw new Aviso("Confira as permissões.");
        var lista = codigos.Distinct().ToArray();
        return OperarUsuarios<int>(c, true, $"permissao|{codUsuario}|{valor}|{string.Join(",", lista.Take(60))}|{lista.Length}",
            lista.Length == 1 ? "Permissão do usuário alterada pelo HELP" : $"{lista.Length} permissões do usuário {(valor ? "marcadas" : "desmarcadas")} pelo HELP", async (db, tx) =>
        {
            var col = await ColunasUsuario(db, tx, ct);
            var sets = "Valor=@v" + (col.GravacaoPermissao ? ",DataHoraUltimaGravacao=GETDATE(),UsuarioUltimaGravacao=LEFT(@por,50)" : "");
            int n = await db.ExecuteAsync(new CommandDefinition($"UPDATE dbo.UsuarioPermissao SET {sets} WHERE CodUsuario=@codUsuario AND Codigo IN @lista",
                new { v = valor ? "S" : "N", por = Por(c.Destino), codUsuario, lista }, tx, 15, cancellationToken: ct));
            if (n != lista.Length) throw new Aviso("As permissões mudaram. Abra o usuário novamente.");
            return (n, n);
        }, ct);
    }

    // Copia os valores das permissões de outro usuário para este (mesma permissão = mesmo valor)
    internal Task<int> CopiarPermissoesLoja(Catalogo c, int deUsuario, int paraUsuario, CancellationToken ct)
    {
        if (deUsuario <= 0 || paraUsuario <= 0 || deUsuario == paraUsuario) throw new Aviso("Escolha outro usuário para copiar.");
        return OperarUsuarios<int>(c, true, $"copiar|{deUsuario}|{paraUsuario}", $"Permissões copiadas do usuário {deUsuario} para o {paraUsuario} pelo HELP", async (db, tx) =>
        {
            var col = await ColunasUsuario(db, tx, ct);
            if (await db.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(1) FROM dbo.Usuario WHERE Codigo IN (@deUsuario,@paraUsuario)", new { deUsuario, paraUsuario }, tx, 8, cancellationToken: ct)) != 2)
                throw new Aviso("Usuário não encontrado na loja.");
            await CompletarPermissoes(db, tx, paraUsuario, c.Destino, col, ct);
            var sets = "d.Valor=o.Valor" + (col.GravacaoPermissao ? ",d.DataHoraUltimaGravacao=GETDATE(),d.UsuarioUltimaGravacao=LEFT(@por,50)" : "");
            int n = await db.ExecuteAsync(new CommandDefinition($"""
                UPDATE d SET {sets}
                FROM dbo.UsuarioPermissao d
                CROSS APPLY (SELECT TOP (1) x.Valor FROM dbo.UsuarioPermissao x
                             WHERE x.CodUsuario=@deUsuario AND x.Permissao=d.Permissao ORDER BY x.Codigo) o
                WHERE d.CodUsuario=@paraUsuario AND ISNULL(d.Valor,'')<>ISNULL(o.Valor,'')
                """, new { deUsuario, paraUsuario, por = Por(c.Destino) }, tx, 15, cancellationToken: ct));
            return (n, n);
        }, ct);
    }

    // Crachá: gera um novo código (como o desktop) e devolve as barras Code 128 para montar a imagem
    internal Task<CrachaLoja> GerarCrachaLoja(Catalogo c, int codUsuario, CancellationToken ct)
    {
        if (codUsuario <= 0) throw new Aviso("Usuário inválido.");
        var token = "EVT-" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant();
        return OperarUsuarios<CrachaLoja>(c, true, $"cracha|{codUsuario}", "Crachá gerado pelo HELP", async (db, tx) =>
        {
            var col = await ColunasUsuario(db, tx, ct);
            if (!col.Cracha) throw new Aviso("Este banco ainda não tem a coluna CodigoCracha (atualize o Comercial da loja).");
            // UPDATE e SELECT separados (OUTPUT sem INTO falha quando a tabela tem trigger)
            var nome = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition("""
                UPDATE dbo.Usuario SET CodigoCracha=@token WHERE Codigo=@codUsuario;
                IF @@ROWCOUNT=1 SELECT ISNULL(Usuario,'') FROM dbo.Usuario WHERE Codigo=@codUsuario;
                """, new { token, codUsuario }, tx, 8, cancellationToken: ct)) ?? throw new Aviso("Usuário não encontrado na loja.");
            return (new CrachaLoja(nome.Trim(), token, Code128B(token)), 1);
        }, ct);
    }

    // ── Apoio ────────────────────────────────────────────────
    private sealed record ColunasLoja(bool DescVenda, bool DescReceber, bool GravacaoUsuario, bool GravacaoPermissao, bool Cracha);

    private static async Task<ColunasLoja> ColunasUsuario(SqlConnection db, SqlTransaction? tx, CancellationToken ct)
    {
        var nomes = (await db.QueryAsync<string>(new CommandDefinition("""
            SELECT CASE WHEN object_id=OBJECT_ID(N'dbo.UsuarioPermissao') THEN 'P.' ELSE 'U.' END + name
            FROM sys.columns WHERE object_id IN (OBJECT_ID(N'dbo.Usuario'),OBJECT_ID(N'dbo.UsuarioPermissao'))
            """, transaction: tx, commandTimeout: 8, cancellationToken: ct))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var obrig in new[] { "U.Usuario", "U.Senha", "U.Inativo", "U.CodEmp", "U.CodVendedor", "P.CodUsuario", "P.Permissao", "P.Valor", "P.Tipo", "P.Grupo", "P.Descricao", "P.Observacao" })
            if (!nomes.Contains(obrig)) throw new Aviso($"O banco da loja não tem a coluna {obrig[2..]} em {(obrig[0] == 'U' ? "Usuario" : "UsuarioPermissao")}.");
        return new ColunasLoja(
            nomes.Contains("U.PercentualDescontoVenda"), nomes.Contains("U.PercentualDescontoBaixaReceber"),
            nomes.Contains("U.DataHoraUltimaGravacao") && nomes.Contains("U.UsuarioUltimaGravacao"),
            nomes.Contains("P.DataHoraUltimaGravacao") && nomes.Contains("P.UsuarioUltimaGravacao"),
            nomes.Contains("U.CodigoCracha"));
    }

    private static string Por(DestinoQuery a) => ("HELP " + a.Usuario).Trim();

    private static string Lit(string s) => "N'" + s.Replace("'", "''") + "'";

    private static readonly string ValoresPadrao = string.Join(",\n",
        PermissoesPadrao.Select(p => $"({Lit(p.Permissao)},{Lit(p.Tipo)},{Lit(p.Descricao)},{Lit(p.Grupo)},{Lit(p.Observacao)},{(p.SoFechamentoPedido ? 1 : 0)})"));

    // Cria para o usuário as permissões que ainda não existem (lista do desktop + as que já existem para outros usuários), sempre com N
    private static Task<int> CompletarPermissoes(SqlConnection db, SqlTransaction? tx, int codUsuario, DestinoQuery a, ColunasLoja col, CancellationToken ct)
    {
        var extras = col.GravacaoPermissao ? ",DataHoraUltimaGravacao,UsuarioUltimaGravacao" : "";
        var valores = col.GravacaoPermissao ? ",GETDATE(),LEFT(@por,50)" : "";
        var sql = SqlPermissoesFaltando($"""
            INSERT dbo.UsuarioPermissao(CodUsuario,Tipo,Permissao,Descricao,Grupo,Observacao,Valor{extras})
            SELECT @codUsuario,LEFT(t.Tipo,50),LEFT(t.Permissao,80),LEFT(t.Descricao,80),LEFT(t.Grupo,50),LEFT(t.Observacao,200),'N'{valores}
            FROM todas t;
            SELECT @@ROWCOUNT;
            """, col);
        return db.ExecuteScalarAsync<int>(new CommandDefinition(sql, new { codUsuario, por = Por(a) }, tx, 20, cancellationToken: ct));
    }

    // "todas" = permissões que o usuário ainda não tem (lista do desktop + as que já existem para outros usuários)
    // COLLATE DATABASE_DEFAULT: bancos restaurados de outro servidor podem ter colunas com outra collation
    private static string SqlPermissoesFaltando(string final, ColunasLoja col) => $"""
        DECLARE @fechamento bit = 0;
        IF OBJECT_ID(N'dbo.ParametroDinamico',N'U') IS NOT NULL
            AND EXISTS(SELECT 1 FROM dbo.ParametroDinamico WHERE Parametro='UTILIZA_APLICACAO_FECHAMENTO_PEDIDO_CLIENTE' AND CONVERT(varchar(5),Valor)='S')
            SET @fechamento = 1;
        WITH padrao AS (
            SELECT Permissao,Tipo,Descricao,Grupo,Observacao FROM (VALUES
            {ValoresPadrao}
            ) c(Permissao,Tipo,Descricao,Grupo,Observacao,SoFechamento)
            WHERE c.SoFechamento=0 OR @fechamento=1
        ), outros AS (
            SELECT Permissao COLLATE DATABASE_DEFAULT Permissao, MAX(Tipo) COLLATE DATABASE_DEFAULT Tipo,
                   MAX(Descricao) COLLATE DATABASE_DEFAULT Descricao, MAX(Grupo) COLLATE DATABASE_DEFAULT Grupo,
                   MAX(Observacao) COLLATE DATABASE_DEFAULT Observacao
            FROM dbo.UsuarioPermissao
            WHERE ISNULL(Permissao,'')<>'' AND Permissao COLLATE DATABASE_DEFAULT NOT IN (SELECT Permissao FROM padrao)
            GROUP BY Permissao
        ), todas AS (
            SELECT u.* FROM (SELECT * FROM padrao UNION ALL SELECT * FROM outros) u
            WHERE NOT EXISTS(SELECT 1 FROM dbo.UsuarioPermissao p
                             WHERE p.CodUsuario=@codUsuario AND p.Permissao COLLATE DATABASE_DEFAULT=u.Permissao)
        )
        {final}
        """;

    private async Task<T> OperarUsuarios<T>(Catalogo c, bool gravar, string resumo, string motivo,
        Func<SqlConnection, SqlTransaction?, Task<(T valor, int total)>> operar, CancellationToken ct)
    {
        var a = c.Destino;
        var acao = gravar ? QueryComando.Acao.Alterar : QueryComando.Acao.Consultar;
        if (gravar && !c.Permissoes.Alterar) throw new UnauthorizedAccessException();
        if (!EmUso.TryAdd(a.Id, 0)) throw new Aviso("Aguarde a conclusão da consulta em andamento.");
        try
        {
            await AutorizarQuery(a.Empresa, a.Usuario, acao, c.Ticket, a.Cliente, ct);
            var (atual, cifra) = await ResolverQuery(a.Empresa, a.Cliente, a.Id, a.Usuario, ct);
            if (atual != a) throw new Aviso("Destino alterado. Reabra a Query.");
            await using var db = BancoLoja.Criar(a.Ip, a.Banco, a.Porta, a.Id, cifra, a.Instancia);
            await ConectarQuery(db, a, ct);
            if (await db.ExecuteScalarAsync<int>(new CommandDefinition("""
                SET LOCK_TIMEOUT 4000;
                SELECT CASE WHEN DB_ID()>4 AND DB_NAME()=@Banco AND @@SERVICENAME=@Instancia
                    AND OBJECT_ID(N'dbo.Usuario',N'U') IS NOT NULL AND OBJECT_ID(N'dbo.UsuarioPermissao',N'U') IS NOT NULL THEN 1 ELSE 0 END
                """, new { a.Banco, a.Instancia }, commandTimeout: 8, cancellationToken: ct)) != 1)
                throw new Aviso("Confira o banco, a instância e as tabelas Usuario e UsuarioPermissao da loja.");
            await using var log = Abrir();
            long id = await IniciarLog(log, a, "Usuario", acao, resumo, motivo, gravar, ct);
            bool commit = false;
            try
            {
                await using var tx = gravar ? (SqlTransaction)await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct) : null;
                var (valor, total) = await operar(db, tx);
                if (tx != null)
                {
                    await AutorizarQuery(a.Empresa, a.Usuario, QueryComando.Acao.Alterar, c.Ticket, a.Cliente, ct);
                    if ((await ResolverQuery(a.Empresa, a.Cliente, a.Id, a.Usuario, ct)).alvo != a)
                        throw new Aviso("Destino alterado. Reabra a Query.");
                    ct.ThrowIfCancellationRequested();
                    commit = true;
                    await tx.CommitAsync(CancellationToken.None);
                }
                if (await FecharLog(log, id, gravar ? "Confirmada" : "Concluída", total) != 1) throw new Aviso("Confira a auditoria.");
                return valor;
            }
            catch
            {
                try { await FecharLog(log, id, commit ? "Verificar confirmação" : "Não concluída", null); } catch (SqlException) { }
                if (commit) throw new Aviso($"Confira o usuário antes de repetir a operação. Log {id}.");
                throw;
            }
        }
        finally { EmUso.TryRemove(a.Id, out _); }
    }

    // Code 128 (conjunto B): devolve as larguras barra/espaço em sequência, começando por barra
    private static readonly string[] PadroesCode128 =
    [
        "212222","222122","222221","121223","121322","131222","122213","122312","132212","221213",
        "221312","231212","112232","122132","122231","113222","123122","123221","223211","221132",
        "221231","213212","223112","312131","311222","321122","321221","312212","322112","322211",
        "212123","212321","232121","111323","131123","131321","112313","132113","132311","211313",
        "231113","231311","112133","112331","132131","113123","113321","133121","313121","211331",
        "231131","213113","213311","213131","311123","311321","331121","312113","312311","332111",
        "314111","221411","431111","111224","111422","121124","121421","141122","141221","112214",
        "112412","122114","122411","142112","142211","241211","221114","413111","241112","134111",
        "111242","121142","121241","114212","124112","124211","411212","421112","421211","212141",
        "214121","412121","111143","111341","131141","114113","114311","411113","411311","113141",
        "114131","311141","411131","211412","211214","211232","2331112"
    ];

    internal static string Code128B(string texto)
    {
        var sb = new StringBuilder(PadroesCode128[104]);
        int soma = 104;
        for (int i = 0; i < texto.Length; i++)
        {
            int v = texto[i] - 32;
            if (v is < 0 or > 94) throw new Aviso("Código do crachá inválido.");
            sb.Append(PadroesCode128[v]);
            soma += v * (i + 1);
        }
        sb.Append(PadroesCode128[soma % 103]).Append(PadroesCode128[106]);
        return sb.ToString();
    }
}
