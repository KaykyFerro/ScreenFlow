#!/bin/sh
# Monta a configuração final do coturn em memória: realm, IP externo (se houver) e o segredo compartilhado com o rendezvous.
# Falha fechada: sem segredo legível e forte o coturn NÃO sobe (um segredo vazio deixaria qualquer um gerar credenciais).
set -eu
umask 077
secret_file=/run/secrets/turn_secret
if [ ! -r "$secret_file" ]; then echo "coturn: não consigo ler $secret_file (permissões: veja docs/REDE-PRIVADA-SERVIDOR.md)" >&2; exit 1; fi
secret=$(cat "$secret_file")
if [ "${#secret}" -lt 32 ]; then echo "coturn: o segredo em secrets/turn_secret precisa de 32+ caracteres" >&2; exit 1; fi
if [ -z "${TURN_REALM:-}" ]; then echo "coturn: defina TURN_REALM no .env" >&2; exit 1; fi
conf=/tmp/turnserver.conf
cp /etc/coturn/turnserver.conf "$conf"
printf 'realm=%s\n' "$TURN_REALM" >> "$conf"
# Teto de banda por sessão de relay, em bytes/s (padrão 6250000 = 50 Mbit/s; uma transmissão em alta qualidade passa de 10).
max_bps=${TURN_MAX_BPS:-6250000}
case "$max_bps" in ''|*[!0-9]*) echo "coturn: TURN_MAX_BPS precisa ser um número de bytes por segundo" >&2; exit 1;; esac
printf 'max-bps=%s\n' "$max_bps" >> "$conf"
if [ -n "${TURN_EXTERNAL_IP:-}" ]; then printf 'external-ip=%s\n' "$TURN_EXTERNAL_IP" >> "$conf"; fi
printf 'static-auth-secret=%s\n' "$secret" >> "$conf"
unset secret
exec turnserver -c "$conf"
