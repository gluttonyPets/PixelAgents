#!/bin/bash
set -e

cd "$(dirname "$0")"

# Cargar variables de entorno si existe .env
if [ -f .env ]; then
    echo "📋 Cargando configuración desde .env..."
    set -a
    source .env
    set +a
fi

# Validar configuración crítica para Buffer (solo advertencia, no bloquea el deploy)
if [ -z "$PUBLIC_IP" ] || [ "$PUBLIC_IP" = "localhost" ]; then
    echo ""
    echo "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━"
    echo "⚠️  ADVERTENCIA: PUBLIC_IP no está configurado correctamente"
    echo "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━"
    echo ""
    echo "  PUBLIC_IP: ${PUBLIC_IP:-'(vacío)'}"
    echo ""
    echo "  Si usas Buffer para publicar en redes sociales, necesitas"
    echo "  configurar PUBLIC_IP con tu IP pública o dominio."
    echo ""
    echo "  Ver: docs/BUFFER_SETUP.md para más información"
    echo ""
    echo "━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━━"
    echo ""
fi

# Rama que se despliega. Configurable por si el servidor sigue otra distinta.
DEPLOY_BRANCH="${DEPLOY_BRANCH:-main}"

# ── Bloqueo de despliegues concurrentes ────────────────────────────────────
# Un unico despliegue a la vez en toda la maquina, aunque haya varios checkouts:
# cada build llega a varios cientos de MB y dos solapados agotan el servidor.
# Si ya hay uno en curso, este espera; si ademas ya hay otro esperando en este
# mismo checkout, sobra: el que espera hara `git pull` y traera lo ultimo.
# El kernel suelta el lock al terminar el proceso, asi que no queda huerfano.
LOCK_DIR=/run/lock
[ -d "$LOCK_DIR" ] && [ -w "$LOCK_DIR" ] || LOCK_DIR=/tmp
LOCK_FILE="$LOCK_DIR/pixelagents-deploy-sh.lock"
COLA_FILE="$LOCK_DIR/pixelagents-deploy-sh-$(pwd -P | cksum | cut -d' ' -f1).cola"
# Se abren en solo lectura para que sirvan a root y al usuario normal por igual.
for f in "$LOCK_FILE" "$COLA_FILE"; do
    [ -e "$f" ] || (umask 022; : > "$f")
done
exec 8<"$COLA_FILE" 9<"$LOCK_FILE"

# flock devuelve 1 si el lock esta ocupado; cualquier otro error (no instalado, por
# ejemplo) no significa que haya otro despliegue: se avisa y se despliega sin lock.
# Solo se usa `-n`, que tambien existe en el flock de BusyBox.
lock_ocupado() {
    local rc=0
    flock -n "$1" 2>/dev/null || rc=$?
    if [ "$rc" -gt 1 ]; then
        echo "⚠️  flock no funciona aqui (codigo $rc): se despliega sin bloqueo." >&2
    fi
    [ "$rc" -eq 1 ]
}

if lock_ocupado 9; then
    if lock_ocupado 8; then
        echo "⏭️  Ya hay un despliegue en curso y otro en espera, que traera lo ultimo. Salgo."
        exit 0
    fi
    echo "⏳ Hay otro despliegue en curso; espero a que termine..."
    LIMITE=$((SECONDS + ${DEPLOY_LOCK_TIMEOUT:-1800}))
    while lock_ocupado 9; do
        if [ "$SECONDS" -ge "$LIMITE" ]; then
            echo "❌ El otro despliegue no ha terminado a tiempo. No se despliega." >&2
            exit 1
        fi
        sleep 2
    done
fi
exec 8<&-

# Sin el descriptor del lock: git puede dejar un `gc` en segundo plano.
git pull origin "$DEPLOY_BRANCH" 9<&-

# ── Sello del build ────────────────────────────────────────────────────────
# El SHA que se sella es el de HEAD de ESTE checkout, que no tiene por que
# coincidir con lo que hay en GitHub: si el servidor arrastra commits locales,
# un merge del propio `git pull` o cambios sin commitear, el pie acababa
# mostrando un hash que no existe en el repositorio y no habia forma de
# rastrearlo. Cuando pasa, se marca en el propio sello en vez de mentir.
GIT_COMMIT="$(git rev-parse --short=7 HEAD)"

if git rev-parse --verify --quiet "origin/${DEPLOY_BRANCH}" >/dev/null \
   && ! git merge-base --is-ancestor HEAD "origin/${DEPLOY_BRANCH}"; then
    GIT_COMMIT="${GIT_COMMIT}-local"
    echo ""
    echo "⚠️  Este checkout tiene commits que NO estan en origin/${DEPLOY_BRANCH}."
    echo "    HEAD:                    $(git rev-parse HEAD)"
    echo "    origin/${DEPLOY_BRANCH}: $(git rev-parse "origin/${DEPLOY_BRANCH}" 2>/dev/null || echo '(desconocido)')"
    echo "    El sello se marca como '-local': lo desplegado no es lo que hay en GitHub."
fi

if ! git diff --quiet || ! git diff --cached --quiet; then
    GIT_COMMIT="${GIT_COMMIT}-sucio"
    echo ""
    echo "⚠️  Hay cambios sin commitear en el servidor; el sello se marca como '-sucio'."
fi

export GIT_COMMIT
# En UTC e ISO-8601: el servidor lo convierte a hora de Madrid al mostrarlo.
export BUILD_DATE=$(date -u '+%Y-%m-%dT%H:%M:%SZ')

# `docker compose` lee .env por su cuenta: si ahi hay un GIT_COMMIT o un
# BUILD_DATE viejos, se colarian en el contenedor y volverian a falsear el pie.
if [ -f .env ] && grep -qE '^[[:space:]]*(GIT_COMMIT|BUILD_DATE)=' .env; then
    echo ""
    echo "⚠️  .env define GIT_COMMIT o BUILD_DATE. Quitalos: el sello lo calcula este script."
fi

echo ""
echo "🚀 Iniciando despliegue..."
echo "   Commit: $GIT_COMMIT"
echo "   Fecha: $BUILD_DATE"
echo "   URL: http://${PUBLIC_IP:-localhost}:${APP_PORT:-8080}"
echo ""

# ── Limpieza de Docker ─────────────────────────────────────────────────────
# La cache de build se conserva entre despliegues: es lo que evita restaurar NuGet
# y recompilar lo que no ha cambiado. Solo se borra lo que lleva 14 dias sin usarse
# y, si aun asi queda poco disco, toda. Afecta a imagenes huerfanas y cache de
# build: NUNCA a volumenes (pgdata = base de datos, media = archivos).
MIN_DISCO_GB="${DEPLOY_MIN_DISCO_GB:-5}"
limpiar_docker() {
    docker image prune -f >/dev/null || true
    docker builder prune -af --filter until=336h >/dev/null || true
    local libre_gb
    libre_gb=$(( $(df -Pk / | awk 'NR==2 {print $4}') / 1024 / 1024 ))
    if [ "$libre_gb" -lt "$MIN_DISCO_GB" ]; then
        echo "   Quedan ${libre_gb} GB libres (minimo ${MIN_DISCO_GB}): se borra toda la cache de build."
        docker builder prune -af >/dev/null || true
    fi
}

echo "🧹 Liberando espacio antes del build..."
limpiar_docker
df -h / | tail -1 | awk '{print "   Disco libre: " $4 " de " $2}'

# Red compartida con el proxy del puerto 80 (ficheros publicos para Buffer).
docker network create media-proxy >/dev/null 2>&1 || true
# --pull recoge los parches de las imagenes base (y con ellas rehace el apt-get).
# DEPLOY_NO_CACHE=1 fuerza una reconstruccion completa.
BUILD_ARGS=(--pull)
if [ "${DEPLOY_NO_CACHE:-0}" = "1" ]; then
    BUILD_ARGS+=(--no-cache)
fi
INICIO_BUILD=$SECONDS
docker compose build "${BUILD_ARGS[@]}"
echo "⏱️  Build: $((SECONDS - INICIO_BUILD)) s"
docker compose up -d

# La imagen que se estaba ejecutando pasa a huerfana al arrancar la nueva.
echo "🧹 Borrando la imagen anterior..."
limpiar_docker
df -h / | tail -1 | awk '{print "   Disco libre: " $4 " de " $2}'

echo ""
echo "✅ Despliegue completado"
echo "   URL: http://${PUBLIC_IP:-localhost}:${APP_PORT:-8080}"
echo "   Logs: docker compose logs -f pixelagents"
echo ""
