# Servidor independente: distribuição pausada

<badge>Arquivado para desenvolvimento futuro</badge>

A distribuição do **servidor independente** para Windows e Linux está pausada nesta linha do ScreenFlow.

O código e os workflows anteriores foram preservados na branch
[`archive/standalone-server-1.6.0`](https://github.com/KaykyFerro/ScreenFlow/tree/archive/standalone-server-1.6.0).
Eles não fazem parte do build do desktop, não são compilados pelos workflows ativos e não são anexados às releases.

## Como usar o ScreenFlow nesta linha

O caminho recomendado é conectar os PCs diretamente:

1. Instale o [Radmin VPN](https://www.radmin-vpn.com/) ou o [Tailscale](https://tailscale.com/) nos PCs.
2. Coloque todos os participantes na mesma rede lógica.
3. Abra o ScreenFlow no Windows em cada PC.
4. No host, abra **Transmitir** e inicie a transmissão.
5. No viewer, abra **Assistir** e selecione a transmissão encontrada ou informe o IP da VPN.

No modo ponto a ponto, a mídia vai diretamente do host para cada viewer. O aplicativo não depende de um servidor Linux nem de um executável de servidor separado.

## O que foi pausado

- Publicação do programa independente para Windows x64.
- Publicação do programa independente para Linux x64 e ARM64.
- Instalador de serviço Linux/systemd.
- Workflows dedicados de build, smoke test e publicação desses pacotes.
- Inclusão dos arquivos `ScreenFlow-Servidor-*` nas releases.

O suporte a Radmin VPN e Tailscale no aplicativo desktop continua ativo. O modo de relay incorporado ao aplicativo permanece no código por compatibilidade, mas não é necessário para a conexão direta recomendada nesta etapa.

## Retomada futura

Para retomar o servidor independente, consulte a branch arquivada e traga o projeto de volta em uma mudança isolada, com CI e release próprios. Não copie os workflows antigos diretamente para a linha desktop sem revisar dependências, portas, segurança e os testes de instalação.
