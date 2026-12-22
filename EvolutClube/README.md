# EvolutClube

Aplicação C# ASP.NET Core 8 para IIS, seguindo o projeto web EvolutComercial. O ERP desktop não foi alterado.

## Demonstração local

Abra EvolutClube.sln e inicie o perfil EvolutClube ou execute `dotnet run --project EvolutClube` na pasta da solução. Acesse http://127.0.0.1:5287/demo. A loja demo e as ofertas fictícias existem somente em Development com Demonstracao=true. Nesse endereço, o formulário valida os campos sem gravar. Não use dados reais no teste.

## Cadastro central pelo Help

1. Execute Scripts/2026-12-21_EvolutClubeLoja.sql do EvolutCRM uma vez no banco do Help. A tabela dbo.EvolutClubeLoja vincula o endereço ao cliente da empresa do Help. A conta do CRM precisa ler, inserir e atualizar essa tabela. A conta central do clube precisa ler dbo.EvolutClubeLoja e dbo.Cliente, inclusive com autenticação integrada.
2. Atualize o Help e o EvolutClube. Em Cadastros > Clientes, abra o mercado, confirme o CNPJ e o apelido público, marque Disponibilizar o clube no site e digite mercadosaojose. Informe somente o código da empresa no banco do mercado. Salve. O endereço será https://clube.evoluttech.com/mercadosaojose. A identificação segue o mesmo CNPJ da VPN do Comercial. A página exibe o apelido ou, se estiver vazio, o nome do cadastro.
3. A configuração central vale na próxima consulta. Para suspender, desmarque a opção e salve. O endereço permanece reservado. Um cliente inativo não disponibiliza o clube. Cada cliente do Help tem um único endereço. Evite alterar endereços já impressos em QR Codes.
4. Mantenha Lojas vazio no appsettings.json para administrar os links exclusivamente pelo Help. Entradas locais preexistentes têm prioridade. Remova a entrada local correspondente ao migrar a loja. No perfil de demonstração sem conexão central configurada, use apenas /demo. Desative Demonstracao para testar a autenticação integrada.
5. A logo e as cores vêm de Empresa.Logo, CorEscura e CorClara no banco da loja. Formatos aceitos incluem 21;100;148, 21,100,148, 21 100 148, #156494 e FF156494. O tema padrão é mantido na ausência de cores válidas.
6. O script Sql/Instalar.sql continua necessário uma vez no banco do mercado para a adesão. Se instalou a versão que pedia cidade e tipo de contribuinte, execute novamente o script central do Help e o do mercado e publique os dois projetos juntos. As adesões existentes são preservadas. Conferir também as instruções de acesso à VPN, permissões e publicação abaixo.

## Banco do mercado, configuração local opcional e publicação

1. Em homologação, execute Sql/Instalar.sql via SSMS em cada **banco de mercado**. O script cria a tabela de adesões e instala ou atualiza dbo.EvolutClubeAtivar. Não execute no banco central. Confira se Cliente.Codigo é gerado automaticamente, se o tamanho de Celular comporta 15 caracteres e se as colunas coincidem com o cadastro enviado. Para numeração manual, adapte a rotina de geração do ERP antes de habilitar a loja.
2. Somente para lojas configuradas fora do Help, em EvolutClube/appsettings.json, substitua a seção Lojas pelo modelo de lojas.exemplo.json. Cada chave corresponde ao caminho após a barra. Exemplo de endereço após publicar no domínio configurado: https://clube.evoluttech.com/mercado-centro . Use letras minúsculas sem acentos, números e hífen. Crie uma entrada por loja.
3. Nome é o texto que acompanha a logo de Empresa.Logo. Cnpj tem 14 dígitos sem máscara e precisa identificar o servidor no Help e a empresa ativa na base do mercado. CodEmp corresponde a Empresa.Codigo. Os números no exemplo são ilustrativos. Reinicie o aplicativo após mudar as lojas.
4. Use a conexão central do Help em ConnectionStrings__Connection no ambiente do IIS. Sem configuração, o acesso integrado local usa dbo.EvolutComercial_ResolverServidorVPN e a identidade do pool precisa de EXECUTE. A descoberta via Help/VPN e a proteção das credenciais são as mesmas do Comercial. Hospede no Windows que consegue ler as credenciais protegidas pelo Help. Nenhuma senha foi copiada. A implementação herdada de BancoLoja usa o login sa. Antes de expor ao público, configure um login de acesso restrito por loja nas variáveis de ambiente AcessoLoja__00000000000000__Usuario e AcessoLoja__00000000000000__Senha, substituindo os zeros pelo CNPJ. Essa configuração substitui o login herdado. Se apenas uma variável for preenchida o acesso falha. Permissões de loja necessárias para a aplicação: SELECT em Empresa, Produto, ProdutoPreco e EXECUTE em dbo.EvolutClubeAtivar com a mesma cadeia de propriedade.
5. Revise o aviso de dados com o mercado. A adesão é opcional. O sistema valida o formato do celular e os dígitos do CPF, sem comprovar a titularidade por SMS. Para um CPF único de cliente NORMAL ativo, a adesão usa o código existente, mesmo com celular ou nome diferentes e com crediário liberado. CPF duplicado, pessoa jurídica, cliente inativo ou adesão desativada exigem atendimento na loja. Não há alteração automática de crédito anterior.
6. Para publicar, execute `dotnet publish EvolutClube/EvolutClube.csproj -c Release -o publicacao` e configure um site IIS dedicado com ASP.NET Core Hosting Bundle 8, HTTPS e ambiente Production. Não publique a pasta de fontes ou os scripts SQL. Ajuste AllowedHosts se mudar o domínio. Teste o endereço real após configurar o DNS e o certificado.

## Ofertas e PDV

- A página da loja consulta GET /api/{loja}/ofertas na abertura, ao retornar à tela e 10 segundos após cada resposta. Consultas simultâneas da mesma empresa compartilham o resultado por até 2 segundos. Em falha, a lista é retirada e a tentativa se repete. Não há envio instantâneo pelo banco.
- Entram produtos ativos com 0 < PrecoClube < PrecoVenda na empresa. Zerando o preço clube, o produto sai na próxima atualização. A grade pesquisa descrição sem acento ou código. As imagens de Produto.Imagem são carregadas sob demanda. Fotos e logos aceitam PNG, JPEG, GIF, BMP ou WebP de até 3 MiB. O ícone do clube substitui imagens indisponíveis.
- A API POST /api/{loja}/ativar recebe JSON com nome, cpf e celular (somente dígitos para os dois últimos) e aceite booleano. A transação cria Cliente com BloqueiaVendaCrediario='S', LimiteCredito=0 e registra a adesão por empresa. Não envia dados do cliente de volta ao navegador.
- Integre Sql/ConsultaPDV.sql no evento que identifica o cliente no caixa. Parametrize @emp e @cpf. Com uma linha válida, aplique o menor preço elegível e recalcule os itens se o CPF mudar. Mantenha a verificação do bloqueio no pagamento. O PDV precisa dessa integração para conceder o desconto.

## Conferência em homologação

Teste uma inclusão, uma repetição, dois envios simultâneos, cliente já cadastrado com crédito, adesão inativa e loja diferente. Confira a existência de uma única adesão por empresa, CPF formatado e bloqueio S nos novos cadastros. Nos anteriores, confira que os dados e o crédito foram preservados. Verifique o plano da consulta de CPF em bases maiores, pois a normalização pode exigir varredura e bloqueios durante a inclusão. Teste alterar e zerar PrecoClube, produtos sem foto, logo, indisponibilidade de VPN e leitura pelo caixa.

## Confirmação em outro aparelho

Para distinguir a primeira ativação de uma adesão já ativa, reaplique Sql/Instalar.sql na base de cada mercado e publique o EvolutClube atualizado. A resposta da API inclui jaAtivo. A confirmação considera empresa e cliente localizado pelo CPF. O formulário continua validando nome e celular, sem exigir coincidência com o ERP. A segunda tentativa mantém a data original e não altera o telefone. Adesões desativadas continuam exigindo revisão pela loja. A versão antiga da procedure ainda permite adesão, mas não sinaliza a repetição.
