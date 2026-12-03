# ScreenFlow 1.6.0: o chat

O que mudou no chat dos canais e dos servidores, e os limites que ainda valem. (As mensagens privadas não mudaram.)

## O que tem

- **Responder uma mensagem.** Botão direito na mensagem, "Responder". A resposta leva a citação (autor e um trecho de até 80 letras), então aparece mesmo se a original já saiu do histórico. Vai no campo 5 dos extras da mensagem do chat: quem tem versão antiga mostra só o texto.
- **Excluir.** A própria mensagem, sempre. A dos outros, só com a permissão `ManageMessages` do servidor (e a do dono, só o dono). Some para todo mundo, do histórico da sala, do histórico cifrado do servidor e do chat guardado na pasta (que ganha uma linha de "excluída" no `.jsonl`; o arquivo de texto do dia fica como estava, é só um registro). O servidor ScreenFlow (relay) também esquece quando é o autor que exclui.
- **Cancelar o envio.** Na sua própria mensagem que ainda está sendo entregue (alguém não confirmou) ou que tem arquivo compartilhado: para de compartilhar o arquivo, para de reenviar e some para todos.
- **"Fulano está digitando…" / "está gravando áudio…".** Por canal, com animação (três bolinhas, ou o microfone pulsando). O aviso é refeito a cada 3 s e vence em 6 s.
- **Links.** Só `http://`, `https://` e `www.` viram link, e abrem direto no navegador padrão do Windows (sem pergunta). Qualquer outro esquema (`file:`, `javascript:`, `ms-settings:`, `ftp:`, UNC), endereço com usuário e senha (`https://a.com@b.com`) ou sem ponto ("http://abc") nunca vira link.
- **Convite no chat.** Um código `SF2-`/`SF3-` válido vira um cartão com o botão "Entrar no servidor" (se você já está nele, só abre o servidor). O código bruto não aparece.
- **Enquete para expulsar.** Menu da pessoa → "Abrir enquete para expulsar" (precisa de `StartKickPoll`; vota quem tem `VoteKick`). Passa com mais da metade de quem podia votar (de 2 a 6 votos), em até 2 minutos; quem abriu assina a expulsão (1 hora) com os votos assinados como prova, e todo PC confere a prova (`KickPolls.Validate`). O dono nunca sai por enquete.

## Protocolo

- `RoomPacketType.ChatControl = 20`: subtipos digitando (1), excluir (2), abrir enquete (3), voto (4). Só versões 1.6.0 entendem; as antigas ignoram o pacote. Segue as regras de sala privada e servidor (lacrado com a chave).
- O voto assina `SFPOLL1 | etiqueta do servidor | enquete | alvo | início | quem vota | sim/não` com a chave de assinatura dos cargos (P-256). A prova de uma expulsão (até 6 votos "sim", 144 bytes cada) cabe nos 900 bytes de `SpaceSanction.Proof`.

## Limites honestos

- **A enquete não é à prova de quem ataca de dentro.** O servidor é uma sala com chave compartilhada; a "identidade" de cada pessoa é o id que ela diz ter. Quem tem a chave poderia inventar ids e chaves para votar mais de uma vez, e o número de pessoas que podiam votar (`eligible`) vem de quem abre a enquete. O que a regra garante: ninguém expulsa o dono, ninguém sem a permissão abre ou vota (quando os cargos conhecem a chave da pessoa, só a chave dela vale), a prova não vale contra outra pessoa nem fora da janela de 10 minutos, e o resultado é igual em todos os PCs. Para autenticar de verdade cada voto, cada membro precisaria de uma chave ligada ao cargo pelo dono.
- Exclusão e "digitando" são pacotes UDP: a exclusão é enviada 3 vezes, mas quem estava offline na hora pode continuar vendo a mensagem até alguém repassar o histórico já sem ela. O servidor ScreenFlow (relay) só apaga do histórico dele quando o autor exclui; uma exclusão de moderador não passa por ele.
- O chat guardado em pasta (Google Drive) não apaga o `.txt` do dia, só impede a mensagem de voltar quando o app abre.
- Responder e excluir valem nos canais e nos servidores, não nas conversas privadas.
- Nada disso foi testado com cinco PCs reais: o autoteste (`--selftest`, "Chat do servidor") cobre isso no 127.0.0.1 e roda só no Windows.

## Ajustes de segurança (auditoria)

- O app de quem administra cadastra nos cargos a chave de cada pessoa que aparece no servidor, para ela poder votar. O
  cadastro usa só a chave fixada da primeira vez (e só se a pessoa ainda anuncia a mesma), só de quem está abaixo de
  quem cadastra, até 1 a cada 10 segundos e até 256 pessoas. Sem isso, um impostor ficava com o id de outra pessoa e ids
  inventados enchiam os registros até travar expulsões e cargos.
- A enquete segue a hierarquia dos cargos: não dá para abrir enquete contra quem está acima de você (um moderador só sai
  por quem está acima dele).
- Uma enquete nunca encurta uma expulsão ou banimento de quem tem o poder (antes, uma enquete trocava o "para sempre"
  por 1 hora).
- Limite que continua: quem tem a chave do servidor pode aparecer com vários ids enquanto alguém que administra está
  online e ganhar votos com eles. A enquete protege de acidente e de quem tem só um voto; para quem ataca de dentro, o
  caminho é expulsar/banir pelos cargos e trocar o servidor (ver as notas da base).
