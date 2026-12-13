# EvolutComercial · conexão com o Help pelo appsettings.json

1. Faça uma cópia da DLL e do appsettings.json do ComercialWEB fora da pasta publicada. Pare somente o pool ComercialWEB no IIS.
2. Substitua EvolutComercial.dll na pasta física do ComercialWEB. No appsettings.json desse site, copie apenas a seção ConnectionStrings com a chave Connection ativa do Help. Preserve as outras seções. O arquivo appsettings.exemplo.json mostra a posição da chave. O exemplo está vazio e não contém credenciais.
3. Use a conexão com o banco central Evolut. A conta precisa de leitura nas tabelas Cliente, EvolutVPN_Rede, EvolutVPN_Dispositivo, EvolutVPN_EnderecoIP, EvolutVPN_Credencial e EvolutVPN_Comercial e na visão EvolutVPN_CentralEstado. Proteja os arquivos com as permissões do IIS e mantenha os segredos fora do código-fonte e dos backups públicos.
4. Inicie o pool ComercialWEB e teste o login. A instância e o banco da loja continuam no Help. A chave preenchida dispensa o procedimento de autorização do pool. Se estiver vazia ou ausente, o sistema usa a autenticação integrada anterior. Uma conexão preenchida que falhar não é substituída automaticamente.
5. Nas próximas publicações, preserve a configuração do servidor. Para reverter, restaure os dois arquivos com o pool parado.

## Alternativa com a chave ausente ou vazia
# EvolutComercial · acesso local ao Help pelo IIS

## Atualização única na central
1. Confirme no IIS que o site do EvolutComercial usa o pool dedicado ComercialWEB, identidade ApplicationPoolIdentity. O IIS e a instância SQL EVOLUTTECH devem estar na mesma máquina. O SQL deve aceitar conexões locais por memória compartilhada. Preserve backup da publicação anterior.
2. No SSMS, conecte em .\EVOLUTTECH com uma conta administradora. Abra Autorizar-ComercialWEB.sql e execute o arquivo inteiro. Confirme a mensagem de sucesso. O script usa a base Evolut. Ele cria ou atualiza a procedure de resolução do servidor por CNPJ e concede sua execução ao login Windows IIS APPPOOL\ComercialWEB. Não fornece acesso geral às tabelas nem altera os dados das lojas.
3. No Help, em EvolutVPN > Servidor > Detalhes, confirme o nome do banco, a instância opcional e Permitir login. No piloto use crm. Se a tela mostra Manter senha salva e a validação foi bem-sucedida, mantenha a senha. Para uma nova loja, informe a senha SQL na tela HTTPS e escolha Validar e salvar. A senha individual fica protegida pelo Windows, vinculada ao servidor. A opção de senha padrão só é aplicável se já existir uma credencial padrão antiga na máquina.
4. Pare somente o pool ComercialWEB, atualize o site com o conteúdo da pasta Publicacao, preserve personalizações locais do IIS e inicie o pool. Não coloque o SQL na pasta pública. Não precisa executar o configurador PowerShell. Não há dependência do arquivo Help.dat.
5. Acesse https://comercial.evoluttech.com/login e teste com o CNPJ e o usuário comercial da loja. O banco central é Evolut na instância EVOLUTTECH. O servidor da loja é consultado a cada login pelo IP da VPN em TCP 1433. A instância armazenada no Help é conferida pelo SQL. Instâncias em portas diferentes não são atendidas por esta versão.

## Diagnóstico
Se o script falhar, não troque a publicação ainda. Confira se o nome do pool no IIS é ComercialWEB e se o SQL está na mesma máquina. O script pressupõe a versão do Help com o campo de senha SQL. Em caso de falha de login, o log do site informa a etapa Help ou loja e o código SQL. Não envie credenciais ao suporte.
