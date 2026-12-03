# ScreenFlow 1.6.0: base de cargos, servidores e conexão

Esta é a parte de arquitetura da 1.6.0. O chat (enquete de expulsão, apagar e responder mensagens, digitando), a tela
(ao vivo, janela única) e o controle remoto vêm em outras partes, por cima desta.

## O que mudou

- **Dono do servidor ("god")**: quem cria um servidor por convite vira o dono na hora, e o convite novo (`SF3-…`) leva quem
  é o dono. Servidores pela rede do Radmin e os da 1.5 começam sem dono: quem criou abre **Cargos** e vira o dono. O dono
  pode tudo, ninguém expulsa nem tira poder dele, e só ele passa o servidor para outra pessoa.
- **Cargos personalizáveis**: nome, cor, altura e permissões (assistir, transmitir, mensagens, voz, apagar mensagens de
  outros, expulsar, banir, enquete de expulsão, canais, cargos, servidor, convites, controle remoto, silenciar,
  administrador). Cada cargo só mexe em quem está abaixo dele e só dá o que ele mesmo tem. Tudo é assinado e conferido em
  todos os PCs: um app modificado não consegue se dar poder.
- **Pessoas**: dar e tirar cargos (também de quem está offline), expulsar por 1 ou 24 horas, banir e deixar voltar.
- **Foto, nome e cor do servidor** iguais para todo mundo (a foto aparece na lista de servidores).
- **Transmissão só para quem está no servidor**: em Transmitir › "Quem pode assistir". Quem não está no servidor nem vê a
  transmissão; quem foi expulso ou banido é recusado.
- **Conexão automática entre Radmin e Tailscale**: quem transmite atende em todas as redes dele, e quem assiste conecta
  pela primeira que funcionar.

## O que foi conferido

- 708 testes automatizados (14 novos dos cargos: dono, hierarquia, ninguém sobe sozinho, o mesmo resultado em qualquer
  ordem, desfazer ao tirar o poder, registros falsos/de outro servidor/do futuro, troca de dono, convite SF3, pacotes,
  presença, prova da transmissão, ordem e corrida de endereços, chaves fixadas, enquete).
- Autoteste novo (`--autoteste`, no CI do Windows): duas salas do mesmo servidor no 127.0.0.1; dono, cargo dado e
  recebido, tentativa de subir de cargo recusada, transmissão só para membros assistida pelo segundo IP, chave de outro
  servidor recusada, expulsão (some da lista, chat ignorado, transmissão recusada).

## Limites

- **Banir não tira a chave do servidor.** Vale para todo servidor: pela rede do Radmin a pessoa sabe a senha da rede, e
  num servidor por convite ela tem o código do convite (que leva a chave). O banimento corta a pessoa no app de todo
  mundo e nas transmissões só para membros, mas ela pode voltar com outro id (outro PC ou o app reinstalado) e ler o que
  passa no chat e na voz. Para tirar de vez: crie um servidor novo e mande o convite só para quem fica (ou troque a senha
  da rede do Radmin). Trocar a chave do servidor sozinho, como a sala privada da 1.4 faz, fica para uma próxima versão.
- **A identidade no chat é o id que a pessoa diz ter.** Só o que é assinado (cargos, expulsões e a entrada numa
  transmissão só para membros) prova quem fez. Mensagens de texto e presença não
  são assinadas: quem tem a chave do servidor consegue escrever com o nome e o id de outra pessoa.
- A chave de cada pessoa fica fixada na primeira vez que ela aparece no servidor (neste PC) e os cargos continuam com a
  chave que já ligaram a ela. Se a chave muda (outro PC, reinstalou, ou alguém se passando por ela), Cargos avisa e só
  troca quando alguém com poder sobre ela aperta "Aceitar a chave nova".
- Quem é expulso ou perde "Assistir" sai na hora da transmissão só para membros que estava assistindo.
- Gerenciar canais ainda não é conferido por assinatura (a tabela de canais é a da 1.5).
- Se dois PCs reivindicarem o mesmo servidor sem se ver, cada um fica com o seu dono até alguém aceitar o outro em Cargos.
- Versões antigas que estão no servidor veem a transmissão só para membros, mas não conseguem entrar (aparece o pedido de PIN).

## Ainda precisa de PCs reais

Dois PCs no mesmo servidor: virar o dono, criar cargo, dar para o outro, expulsar; transmitir só para o servidor e
assistir pelo Radmin e pelo Tailscale (desligando um dos dois para ver a conexão trocar de rede).
