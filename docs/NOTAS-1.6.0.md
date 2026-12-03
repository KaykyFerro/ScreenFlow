# ScreenFlow 1.6.0: notas da versão

A 1.6.0 junta quatro partes: **servidores com cargos**, **chat melhor**, **tela (AO VIVO, janela única, rede da call)** e
**controle remoto do PC**. Os detalhes de cada parte estão em:

- [Cargos, dono do servidor e conexão automática](./NOTAS-1.6.0-base.md)
- [Chat](./NOTAS-1.6.0-chat.md)
- [Controle remoto](./CONTROLE-REMOTO.md)

## O que tem de novo

| Área | O que mudou |
|---|---|
| Servidores | Dono ("god") do servidor, cargos com permissões personalizáveis (assinados e conferidos em todos os PCs), foto, nome e cor do servidor, expulsar por tempo, banir, passar o servidor. |
| Transmissão | "Quem pode assistir": todos ou só quem está no servidor. Quem está fora nem vê a transmissão. |
| Rede | Quem transmite atende em Radmin, Tailscale e rede local; quem assiste conecta pela primeira que funcionar. Em Configurações dá para escolher a rede preferida da transmissão e da call. |
| Tela | Aviso AO VIVO com as fotos de quem assiste (quase transparente, não aparece na captura), modo janela única (o player fica dentro do ScreenFlow). |
| Chat | Responder, excluir (assinado), cancelar envio, "digitando…" e "gravando…", links só `http(s)` que abrem no navegador padrão, convite vira botão "Entrar no servidor", enquete para expulsar. |
| Controle remoto | Mouse, teclado e controle de jogo virtual, só quando quem transmite libera; tecla de pânico Ctrl+Alt+F12. |

## Auditoria de segurança

Feita antes do fechamento e já incluída: o mouse do controle remoto fica preso na área transmitida (e não anda com a
janela minimizada); o cargo "Pedir controle remoto" é conferido a cada pacote (quem perde o cargo ou é expulso perde o
controle na hora); o instalador do driver do controle virtual só roda se tiver o SHA-256 e o tamanho fixos do arquivo
oficial (conferidos de forma independente) e a assinatura exata do autor, com o arquivo travado até o fim; a enquete não
tira quem está acima de quem a abre; o cadastro automático das chaves dos membros só vale para a chave fixada da primeira
vez e tem limite. O que a auditoria **não** resolve está em "Limites honestos".

## O que foi verificado (CI do Windows, na integração)

- Build Release do app, testes automáticos (792 do núcleo e 26 do Windows na última execução da integração) e instalador.
- `--autoteste` (roda no CI): festa de música, sala da rede, chat e voz, mensagens diretas, arquivos, mensagem de voz,
  figurinhas, **cargos e transmissão só para membros** (dono, cargo recebido assinado, subir de cargo recusado,
  assistir pelo segundo IP, chave de outro servidor recusada, expulsão), **chat do servidor** (resposta com citação,
  digitando e gravando, exclusão só por quem pode, enquete com 3 votos assinados que tira o alvo, dono protegido) e som do
  PC separado por app.
- Capturas das telas (inclui janela única e AO VIVO com fotos).

## O que NÃO foi testado (precisa de dois PCs reais)

Um teste no 127.0.0.1 não prova a comunicação entre PCs. Ficam para validação manual:

1. **Conexão automática Radmin/Tailscale**: dois PCs no mesmo servidor; transmitir só para o servidor e assistir pelo Radmin
   e pelo Tailscale; desligar uma das redes e ver a conexão trocar.
2. **Cargos entre PCs**: virar dono, criar um cargo, dar para o outro PC, expulsar e ver o outro PC perder o acesso.
3. **Controle remoto**: mouse, teclado e controle virtual de verdade (SendInput, driver ViGEmBus e a instalação dele,
   XInput), a tecla de pânico com jogo em tela cheia, e o corte quando o host tira a permissão.
4. **Chat com mais de dois PCs**: excluir, cancelar envio, enquete de expulsão com votos de PCs diferentes.
5. **AO VIVO e janela única** com várias transmissões, dois monitores e a tela em tela cheia.
6. **Instalador e atualização** pelo app (1.5.1 → 1.6.0) num Windows real.

## Limites honestos

- Servidores são salas com chave compartilhada: **banir não tira a chave** de quem já a tem. Para tirar de vez, crie um
  servidor novo (ou troque a senha da rede do Radmin).
- Mensagens de texto e presença não são assinadas (só cargos, expulsões, exclusões, enquetes e a entrada na transmissão
  só para membros). Quem tem a chave do servidor consegue escrever com o nome de outra pessoa.
- O controle remoto não alcança janelas de administrador, UAC nem a tela de bloqueio. Vale só em conexões diretas.
- O servidor ScreenFlow independente (Windows/Linux) está **pausado** nesta linha (fonte na branch
  `archive/standalone-server-1.6.0`); o modo relay dentro do app continua, mas o uso recomendado é ponto a ponto.
