# Amigos (Início e amigos)

A tela **Início e amigos** mostra seus amigos (Disponível, Todos, Pendente), as transmissões achadas nas redes (com o selo RADMIN, TAILSCALE ou REDE LOCAL), a aba **Adicionar amigo** e, ao lado, **Ativo agora** (amigos transmitindo ou na voz, com atalho para assistir).

## Como funciona

- Não existe conta nem servidor de amigos. O pedido vai **pela rede, cifrado**, pelo mesmo canal das mensagens diretas (AES-256-GCM com a chave do par; veja `DirectMessages.cs`). Só dá para pedir a quem aparece online numa das suas salas ou servidores com o ScreenFlow 1.5.0 ou mais novo.
- Três pacotes: pedido, aceitação e fim (recusa, cancelamento ou desfazer a amizade). Cada um vai com confirmação e tenta de novo até chegar; nenhum aparece como mensagem na conversa.
- Dois pedidos cruzados viram amizade na hora. Aceitar sem pedido, ou "desfazer" de quem você nunca viu, é ignorado.

## Proteção contra abuso

- No máximo 50 pedidos esperando resposta (o resto fica sem confirmação e a pessoa tenta mais tarde) e 100 pedidos seus esperando.
- Quem pede pela primeira vez entra no limite de conversas novas (10 de uma vez, depois uma por minuto) e não apaga nenhuma conversa sua.
- **Bloquear pedidos** confirma o pacote (para a pessoa parar de tentar) mas não cria nada. Desbloquear fica na aba Pendente.
- Quem só pediu e foi recusado ou cancelado, sem nunca ter conversado, é apagado da lista de contatos ao abrir o app.
- Limite honesto: a chave de quem pede pela primeira vez fica guardada na primeira vista (como nas mensagens diretas); o código de segurança da conversa serve para conferir.
- Pedido com o nome de outra pessoa: se o nome se confunde (sem maiúsculas, acentos, espaços, caracteres invisíveis, 0/o, 1/l, letras cirílicas ou gregas iguais às latinas) com o de um amigo, de alguém com quem você conversa ou de alguém das suas salas, a linha do pedido mostra um aviso, e o Aceitar pede confirmação mostrando o código de segurança para conferir com a pessoa (`FriendNames`, `FriendRow.NameWarning`).

## Não testado em dois PCs

Os testes automáticos cobrem o protocolo entre duas "pessoas" simuladas (`DirectMessageTests.Friends.cs`). Pedido, aceitação e presença entre dois PCs reais ainda precisam de teste manual: Adicionar amigo no PC A, Aceitar no PC B, conferir "Online" e "Ativo agora" quando um transmite.
