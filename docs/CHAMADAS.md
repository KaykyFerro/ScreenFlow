# Chamadas privadas e salas privadas de voz (ScreenFlow 1.8.0)

Este documento descreve o que existe hoje, o que está protegido (e o que não está) e o que faltaria para chamar alguém
pela internet sem uma sala em comum.

## O que existe

- **Chamada 1:1**: botão "Ligar" no cabeçalho da conversa privada. A outra pessoa vê a janela da chamada (Atender, Recusar,
  Silenciar toque), com o nome e a foto de quem liga. Estados: chamando, tocando, atendida, conectando, conectada,
  reconectando (até 15 s sem a pessoa na sala), encerrada, recusada, ocupado, sem resposta (30 s), cancelada, falhou.
- **Sala privada de voz**: "Criar sala privada" na conversa privada. O criador convida amigos (um convite por pessoa, que
  vale só para aquela pessoa e expira em 30 s), vê quem está na sala e quem fala, pode remover alguém (o segredo da sala
  muda) e encerra a sala para todos. Quem foi convidado pode sair. Até 8 pessoas.
- **Histórico de chamadas**: arquivo cifrado `mensagens-diretas/chamadas.history` (só quem, quando, quanto tempo e como
  terminou; nada de áudio nem de conteúdo).
- Avisos para a central de notificações (`AppServices.Call`): `IncomingCall`, `CallMissed`, `CallStateChanged`, `CallEnded`.

## Como funciona

1. **Sinalização**: cada passo da chamada (convite, tocando, atender, recusar, ocupado, cancelar, encerrar, remover, trocar o
   segredo) é um sinal (`CallSignal`, campo 7 do conteúdo da mensagem privada). Vai pelo mesmo caminho e com a mesma cifra
   das mensagens privadas (AES-256-GCM com a chave ECDH P-256 do par), pela sala ou servidor que as duas pessoas têm em comum.
   É **efêmero**: não entra na conversa, não conta como não lido, não vai para a fila de reenvio e expira em 45 s. Só
   chega de amigos ou de quem já tem conversa com você (nunca de bloqueados nem de quem está com a chave trocada). Cada
   sinal tem número de sequência (janela anti-repetição de 32) e hora; sinais repetidos ou vencidos são descartados.
2. **Mídia**: os dois entram num canal de voz efêmero `call-xxxxxxxx` (8 hexadecimais do id da chamada) na sala ou servidor
   em comum. Esse canal não aparece na lista de canais nem entre os membros de voz de quem não está nele.
   Cada quadro de áudio desse canal é lacrado com AES-256-GCM; a chave de cada remetente vem por HKDF-SHA256 do segredo da
   chamada (32 bytes aleatórios que viajam **dentro** do convite, já cifrado por par). O nonce usa uma época aleatória (muda a
   cada entrada) e o número do quadro; o número do quadro e o remetente entram na conferência. Quadros que não abrem,
   repetidos ou de época antiga são descartados. Sem o segredo, entrar no canal não dá som nenhum (e nada sai).
3. **Convites de sala**: o convite (`InviteRoom`) leva um id único, o segredo, onde a sala está e a quem se destina (id e
   resumo da chave de chat privado do convidado). Só o convidado, com o id certo, e uma vez só, entra na lista do criador.
   Remover alguém: o criador troca o segredo e manda o novo só aos que ficam.
4. **Onde fica no código**: `ScreenFlow.Core/Room/CallSignal.cs` (formato, validade, anti-repetição),
   `CallStateMachine.cs`, `CallController.cs` (uma chamada por vez, "ocupado" automático, convites, remoção),
   `CallMedia.cs` (cifra do áudio), `DirectChat.SendCall` e `CallSignalReceived`; `ScreenFlow.App/Services/CallService.cs`
   (voz, sons, histórico), `Windows/CallWindow.cs` (janela, sem roubar o foco), `MainWindow.Calls.cs`.

## O que é protegido, e o que não é

Protegido:

- O **conteúdo dos sinais** (inclusive o segredo da chamada) só é lido por quem tem a chave do par.
- O **áudio** só é decifrado por quem tem o segredo da chamada. O servidor ou PC que repassa os pacotes, e quem tem a chave
  da sala ou do servidor, **não ouve** a chamada: vê pacotes cifrados.
- Chamadas e convites não podem ser disparados por quem não é amigo ou conversa, nem repetidos depois.

Isso só vale como **ponta a ponta** se a chave de chat privado da outra pessoa for a verdadeira. A chave de cada pessoa é
fixada na primeira vez que ela aparece (confiança no primeiro uso, como no WhatsApp e no Signal); se aparecer outra, as chamadas
param até você aceitar. Quem controla a sala no momento do primeiro contato poderia, em tese, trocar a chave anunciada.
Confira o **código de segurança** da conversa (cartão da pessoa) por outro canal para fechar essa brecha.

Não protegido, ou só em parte:

- **Metadados**: o servidor ou a sala veem quem fala com quem, os IPs, os horários, o tamanho dos pacotes, o nome do canal
  `call-xxxxxxxx`, que a pessoa está "na voz" e o **nível de voz** (usado para o indicador de quem fala; fica em claro).
- Sem **sigilo futuro**: a chave do par é estática. Quem guardou os pacotes e depois obtiver a chave privada de chat de uma
  das pessoas poderia ler os sinais (e o segredo) da época.
- Na sala privada, **todos os participantes compartilham o mesmo segredo**: qualquer um pode gravar ou repassar o que ouve, e
  um participante poderia forjar quadros em nome de outro participante. Remover alguém não apaga o que ele já ouviu.
- **Relógios**: os sinais valem 45 s e aceitam até 60 s de adiantamento. PCs com a hora muito errada não conseguem ligar.
- Um amigo mal-intencionado pode tocar vários convites ou ocupar a linha; a defesa é bloquear a pessoa.
- Sem alcance fora de uma sala ou servidor em comum (abaixo).

## Pela internet, sem sala em comum: o que falta

Hoje **não existe** infraestrutura global no ScreenFlow, então a chamada só funciona entre quem está na mesma sala ou
servidor. Quando não há caminho, a interface diz "Fulano não está numa sala ou servidor em comum" em vez de fingir que liga.
A interface `ICallSignaling` (Core) é o ponto de troca: a implementação atual (`DirectCallSignaling`) usa as mensagens
privadas pela sala; uma implementação para a internet precisaria de componentes que o projeto não tem e que precisam ser
escolhidos, hospedados e operados por alguém:

1. **Sinalização / rendezvous**: um serviço que entrega sinais entre dois PCs que não estão na mesma sala (ou um lugar onde
   cada PC publica como ser encontrado), com conexão sempre aberta ou notificação para tocar com o app fechado.
2. **STUN / ICE**: descobrir o endereço público de cada PC e testar os caminhos possíveis, para furar NAT sem abrir portas.
3. **TURN / relay**: repassar o áudio cifrado quando o NAT não deixa o caminho direto (o relay veria só metadados e pacotes
   cifrados, como o servidor de hoje).
4. **Autenticação e presença**: contas ou outra forma de provar quem é quem e de saber quem está online, sem depender da
   confiança no primeiro uso feita numa sala.

Nenhum endereço de serviço foi escolhido neste repositório; a cifra de sinais e de áudio descrita acima continuaria valendo
sobre qualquer um desses componentes.

## Testar de verdade

A lógica (formato, estados, convites, remoção, cifra, anti-repetição) tem testes automáticos no Linux. Dependem de dois PCs
reais com Windows: o toque e a janela, o microfone, a voz entrando e saindo do canal efêmero, a cifra do áudio ponta a ponta
com a sala aberta e com servidor por rede, a reconexão quando alguém sai da sala, e a chamada com vários participantes.
