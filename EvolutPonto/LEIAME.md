# EvolutPonto Web

Solução independente em C# e ASP.NET Core 8 para Windows e IIS, no padrão do Comercial Web. Para abrir no Visual Studio, use EvolutPonto.sln e escolha EvolutPonto como projeto de inicialização. O SQL foi escrito com sintaxe de SQL Server 2008. Valide o driver, TLS e o esquema na versão de servidor usada pela loja.

## Publicação

1. No mesmo Windows do Comercial Web e da central VPN, confira o Hosting Bundle do .NET 8. Crie site próprio na raiz de um domínio com HTTPS e pool dedicado EvolutPonto, sem código gerenciado. Não use subpasta de outro site.
2. Extraia o conteúdo do ZIP do IIS na pasta do site. Preserve web.config. Conceda leitura e execução do site ao pool. Crie App_Data\Chaves e dê permissão de modificar apenas essa pasta a IIS AppPool\EvolutPonto. Preserve-a nas atualizações para manter os terminais ativos.
3. Na raiz do site, ao lado de web.config, crie appsettings.json com o conteúdo de Implantacao\appsettings.exemplo.json e copie somente ConnectionStrings.Connection do Comercial Web publicado. Outra opção é usar a variável de ambiente ConnectionStrings__Connection no pool. Restrinja o acesso ao arquivo. Não coloque credenciais em wwwroot ou no código-fonte. Reinicie o pool.
4. A central deve localizar um único servidor ativo pelo CNPJ, com a configuração comercial habilitada. O navegador não instala VPN. O site usa a VPN da central e a senha protegida da loja no mesmo computador. Se a configuração usa a senha padrão, o pool precisa ler o arquivo existente C:\ProgramData\EvolutTech\EvolutComercial\Central\Loja.dat. A integração mantém o login SQL sa existente do Comercial, com privilégios elevados. Restrinja o acesso ao site e ao servidor.
5. Confirme a conexão VPN e a instância. Na padrão use MSSQLSERVER. Uma porta explícita diferente de 1433 conecta por IP e porta. Instância nomeada com 1433 usa descoberta pelo SQL Browser. Confira o horário do SQL da loja.
6. Antes da produção faça backup e valide em uma base de homologação com Empresa, Usuario, UsuarioPermissao, Colaborador e Ponto compatíveis com o desktop. O cadastro Colaborador é compartilhado pelo banco. Não use em base de várias empresas que precisem de cadastros isolados. Confira CodEmp dos lançamentos antigos. O Web seleciona a empresa pelo CNPJ e não remapeia registros legados da empresa 1.

## Operação

- Ative em Chrome ou Edge atualizado no computador autorizado com CNPJ, nome do terminal, usuário e senha do desktop. A ativação exige apenas uma conta ativa da empresa. Para entrar na administração, habilite no cadastro do usuário, em PONTO, a permissão Acesso ao painel de administração do ponto, chave AcessoAdministracaoPonto no grupo ADMINISTRACAO_PONTO, tipo PERMISSAO e valor S. Não salve a senha administrativa no navegador compartilhado.
- No primeiro acesso, confirme a criação das quatro tabelas EP_ no banco da loja. O script incorporado está em EvolutPonto\Estrutura.sql. Ele não apaga registros existentes. Para preparar manualmente, o responsável pelo banco pode executá-lo previamente na base correta.
- A opção de lembrar mantém o vínculo neste perfil do navegador por até 365 dias. Desmarcada, vale pela sessão do navegador com limite de um dia. Apagar cookies exige reativação. A administração pede credenciais novamente e expira em 20 minutos. Use Voltar ao ponto ao terminar ou Terminais para revogar um vínculo.
- Digite o crachá ou use um leitor que emule teclado e Enter. Aguarde o comprovante. O horário vem do SQL local. Sem resposta, confira o histórico ou repita na mesma tela com o mesmo crachá para reutilizar o identificador da operação. Recarregar a página perde esse identificador. Não há registro offline.
- Os seis primeiros horários ficam na tabela Ponto. O histórico complementar guarda também o excedente. Evite ajustes simultâneos pelo desktop. O relatório trabalha por dia civil, sem parear automaticamente jornadas que atravessam meia-noite. Uma batida ímpar permanece pendente.
- Defina a carga semanal por colaborador e data de vigência. Use 00:00 para folga. Sem escala, um dia sem batida não gera falta automática. Ocorrências exceto falta zeram a carga prevista. Ajustes exigem justificativa. O saldo do período é uma soma simples, sem adicionais, tolerâncias, pagamento ou fechamento de folha.
- Consulte até 366 dias e 30 mil combinações de pessoa e dia. O histórico mostra até 500 eventos recentes. Relatórios permitem Excel e impressão em PDF pelo navegador.
- A restrição de celular usa identificação do navegador. Não comprova localização física nem bloqueia um navegador adulterado ou acesso remoto a um PC autorizado. Para exigir presença na empresa adicione controle de rede ou certificado de dispositivo. O sistema não foi homologado como REP-P.

## Validação antes de liberar

Em homologação, compare cadastro, duas batidas, ajuste, histórico e espelho com o ponto local. Teste negação de usuário sem permissão, reinício do navegador, revogação e queda de VPN. Verifique o comprovante antes de liberar. Para executar testes locais de regras use `dotnet run --project Testes -c Release` na pasta da solução. Para publicar use `dotnet publish EvolutPonto/EvolutPonto.csproj -c Release -o ../PublicacaoPonto` em diretório limpo e sem chaves de testes.
