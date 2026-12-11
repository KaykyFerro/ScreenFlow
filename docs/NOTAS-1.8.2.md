# ScreenFlow 1.8.2: correção da rede privada

Correção de um defeito da 1.8.1. Nada mais mudou: a rede privada continua **experimental**, sem hole punching nem relay e sem teste
entre dois PCs reais (ver [REDE-PRIVADA.md](REDE-PRIVADA.md)).

## O que estava errado

Na 1.8.1, quem abria a tela da rede privada com o serviço instalado e rodando via a mensagem **"O serviço está rodando, mas o
ScreenFlow não conseguiu falar com ele"**, e "Reativar o serviço" não resolvia. O ScreenFlow só fala com o serviço depois de
conferir que o outro lado do canal é mesmo o serviço instalado, e essa conferência abria o processo do serviço para ler o caminho do
executável. O Windows nega essa abertura a um programa **sem administrador**, que é como o ScreenFlow roda para quase todo mundo.
O teste automático da 1.8.1 rodava elevado e por isso nunca viu o problema.

## O que mudou

- A conferência compara o número do processo do outro lado do canal com o que o próprio Windows (gerenciador de serviços) informa
  para o serviço; qualquer conta pode fazer essa pergunta.
- A tela e o registro dizem **o motivo** quando não conseguem falar com o serviço: conta fora da lista de autorizadas, quem responde
  não é o serviço, conexão fechada ou tempo esgotado. O serviço responde "conta não autorizada" em vez de só fechar o canal e
  registra a conta recusada.
- O teste automático do Windows passou a rodar o app **sem administrador** falando com o serviço.

## Como foi verificado, e o limite

No CI do Windows, um cliente sem administrador (grupo Administradores só para negar, sem privilégios, integridade média) teve a
conferência antiga **negada** (acesso negado) e a nova **aceita**, falando com o serviço (`ping` e estado OK). Esse cliente é um token
restrito emulado a partir de um processo elevado: **não é** um usuário comum de verdade nem uma conta de administrador com UAC. Que
esta tenha sido a causa no PC que mostrou o erro é a explicação que bate com o sintoma e com a reprodução, mas **não foi
confirmada nesse PC**. Se a mensagem continuar, o texto agora diz o motivo; vale mandar o arquivo de registro do ScreenFlow.
