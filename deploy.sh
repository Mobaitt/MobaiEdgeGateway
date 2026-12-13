#!/usr/bin/env bash

# 业务说明：部署网关容器并保护本地配置数据库；新版本未通过就绪检查时自动回滚。
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
cd "${SCRIPT_DIR}"

IMAGE_PREFIX="mobai-edge-gateway"
CONTAINER_NAME="mobai-edge-gateway"
PREVIOUS_CONTAINER_NAME="${CONTAINER_NAME}-previous"
DATA_VOLUME="mobai-edge-gateway-data"
OUTPUT_VOLUME="mobai-edge-gateway-output"
# Docker 的强制终止宽限覆盖网关 120 秒预算和宿主 15 秒收尾空间。
STOP_GRACE_PERIOD_SECONDS=150
PORT="${EDGE_GATEWAY_PORT:-5000}"
DEMO_MODE_ENABLED="${DEMO_MODE_ENABLED:-true}"
ENV_FILE="${EDGE_GATEWAY_ENV_FILE:-${SCRIPT_DIR}/deploy/gateway.env}"
REMOTE_IMAGE=""
NO_CACHE=false
ROLLBACK=false

while (( $# > 0 )); do
  case "$1" in
    --image)
      [[ $# -ge 2 ]] || { echo "错误：--image 需要镜像地址。" >&2; exit 2; }
      REMOTE_IMAGE="$2"
      shift 2
      ;;
    --no-cache)
      NO_CACHE=true
      shift
      ;;
    --rollback)
      ROLLBACK=true
      shift
      ;;
    *)
      echo "用法：./deploy.sh [--no-cache | --rollback | --image <digest-pinned-image>]" >&2
      exit 2
      ;;
  esac
done

if [[ "$ROLLBACK" == "true" && ( -n "$REMOTE_IMAGE" || "$NO_CACHE" == "true" ) ]]; then
  echo "错误：回滚不能与镜像地址或 --no-cache 同时使用。" >&2
  exit 2
fi
if [[ -n "$REMOTE_IMAGE" && "$NO_CACHE" == "true" ]]; then
  echo "错误：--no-cache 只适用于本地构建模式。" >&2
  exit 2
fi
if [[ -n "$REMOTE_IMAGE" && ! "$REMOTE_IMAGE" =~ ^[a-z0-9][a-z0-9.-]*(:[0-9]+)?/[a-z0-9][a-z0-9._/-]*@sha256:[a-f0-9]{64}$ ]]; then
  echo "错误：远程更新镜像必须是带完整 sha256 digest 的 OCI 镜像地址。" >&2
  exit 2
fi

HEALTH_TIMEOUT_SECONDS="${EDGE_GATEWAY_HEALTH_TIMEOUT:-180}"
if ! [[ "$HEALTH_TIMEOUT_SECONDS" =~ ^[0-9]+$ ]] || (( HEALTH_TIMEOUT_SECONDS < 30 || HEALTH_TIMEOUT_SECONDS > 3600 )); then
  echo "错误：EDGE_GATEWAY_HEALTH_TIMEOUT 必须在 30 到 3600 秒之间。" >&2
  exit 2
fi

# 判断容器是否存在，用于区分首次部署、升级和恢复流程。
container_exists() {
  docker container inspect "$1" >/dev/null 2>&1
}

# 等待网关就绪端点通过，避免仅凭容器进程存活就切换正式版本。
wait_for_healthy() {
  local name="$1"
  local timeout_seconds="$2"
  local start_seconds=$SECONDS
  local state
  local health

  while (( SECONDS - start_seconds < timeout_seconds )); do
    state="$(docker inspect --format '{{.State.Status}}' "$name" 2>/dev/null || true)"
    [[ "$state" == "running" ]] || return 1

    health="$(docker inspect --format '{{if .State.Health}}{{.State.Health.Status}}{{else}}none{{end}}' "$name" 2>/dev/null || true)"
    [[ "$health" == "healthy" ]] && return 0
    [[ "$health" == "unhealthy" ]] && return 1
    if [[ "$health" == "none" ]] &&
      docker exec "$name" curl --fail --silent --max-time 3 http://127.0.0.1:5000/health/ready >/dev/null 2>&1; then
      return 0
    fi
    sleep 3
  done

  return 1
}

# 清理未就绪的新版本并恢复上一容器；恢复后重新验证就绪状态。
restore_previous() {
  if container_exists "$CONTAINER_NAME"; then
    docker container rm --force "$CONTAINER_NAME" >/dev/null || return 1
  fi
  container_exists "$PREVIOUS_CONTAINER_NAME" || return 1
  docker container rename "$PREVIOUS_CONTAINER_NAME" "$CONTAINER_NAME" || return 1
  docker start "$CONTAINER_NAME" >/dev/null || return 1
  wait_for_healthy "$CONTAINER_NAME" "$HEALTH_TIMEOUT_SECONDS" || return 1

  local previous_image_id
  previous_image_id="$(docker inspect --format '{{.Image}}' "$CONTAINER_NAME")" || return 1
  docker image tag "$previous_image_id" "${IMAGE_PREFIX}:latest" || return 1
  return 0
}

# 本地构建和签名镜像部署都依赖 Docker Engine 作为容器运行时。
if ! command -v docker >/dev/null 2>&1; then
  echo "错误：未找到 Docker，请先安装并启动 Docker。" >&2
  exit 1
fi
docker version --format '{{.Server.Version}}'

# 显式回滚只恢复已保留容器，不构建或拉取新镜像。
if [[ "$ROLLBACK" == "true" ]]; then
  container_exists "$PREVIOUS_CONTAINER_NAME" || {
    echo "错误：没有可回滚的容器：$PREVIOUS_CONTAINER_NAME" >&2
    exit 1
  }
  restore_previous || {
    echo "错误：回滚后的网关未通过就绪检查，请查看容器日志。" >&2
    exit 1
  }
  echo "已回滚到上一版本：$CONTAINER_NAME"
  exit 0
fi

BUILD_ID="$(date -u +%Y%m%d%H%M%S)"
# 远程发布必须使用签名清单固定的 digest，避免标签在部署期间指向不同内容。
if [[ -n "$REMOTE_IMAGE" ]]; then
  IMAGE_TAG="$REMOTE_IMAGE"
  COMMIT="${REMOTE_IMAGE##*@}"
  echo "拉取签名发布指定的摘要镜像：$IMAGE_TAG"
  docker pull "$IMAGE_TAG"
  docker volume create "$DATA_VOLUME" >/dev/null
  docker volume create "$OUTPUT_VOLUME" >/dev/null

  if container_exists "$CONTAINER_NAME"; then
    active_image="$(docker inspect --format '{{.Config.Image}}' "$CONTAINER_NAME" 2>/dev/null || true)"
    if [[ "$active_image" == "$IMAGE_TAG" ]] && wait_for_healthy "$CONTAINER_NAME" "$HEALTH_TIMEOUT_SECONDS"; then
      echo "REMOTE_UPDATE_RESULT=applied"
      exit 0
    fi
  fi
# 本地发布先确认代码无未提交修改，再按提交号构建不可变镜像。
else
  if ! command -v git >/dev/null 2>&1; then
    echo "错误：未找到 Git，请先安装 Git。" >&2
    exit 1
  fi
  if [[ -n "$(git status --porcelain)" ]]; then
    echo "错误：工作区存在未提交改动。请先提交或清理，避免部署非预期代码。" >&2
    exit 1
  fi

  echo "拉取最新代码：origin/master"
  git pull --ff-only origin master
  COMMIT="$(git rev-parse --short=12 HEAD)"
  IMAGE_TAG="${IMAGE_PREFIX}:${COMMIT}-${BUILD_ID}"

  echo "创建或复用数据卷：$DATA_VOLUME、$OUTPUT_VOLUME"
  docker volume create "$DATA_VOLUME" >/dev/null
  docker volume create "$OUTPUT_VOLUME" >/dev/null

  BUILD_ARGS=(build --tag "$IMAGE_TAG")
  if [[ "$NO_CACHE" == "true" ]]; then
    BUILD_ARGS+=(--no-cache)
  fi
  BUILD_ARGS+=(.)
  echo "构建不可变版本镜像：$IMAGE_TAG"
  docker "${BUILD_ARGS[@]}"
fi

# 记录容器切换进度，退出陷阱据此判断是否需要自动回滚。
old_container_stopped=false
old_container_moved=false
new_container_started=false
on_exit() {
  local status=$?
  local remote_result="failed"
  trap - EXIT
  if (( status != 0 )); then
    if [[ "$old_container_moved" == "true" ]]; then
      if restore_previous; then
        echo "新版本部署失败，已自动恢复上一版本。" >&2
        remote_result="rolled-back"
      else
        echo "错误：自动回滚失败，请检查容器状态并恢复备份数据库。" >&2
        remote_result="rollback-failed"
      fi
    elif [[ "$old_container_stopped" == "true" ]] && container_exists "$CONTAINER_NAME"; then
      if docker start "$CONTAINER_NAME" >/dev/null && wait_for_healthy "$CONTAINER_NAME" "$HEALTH_TIMEOUT_SECONDS"; then
        remote_result="rolled-back"
      else
        remote_result="rollback-failed"
      fi
    elif [[ "$new_container_started" == "true" ]] && container_exists "$CONTAINER_NAME"; then
      docker container rm --force "$CONTAINER_NAME" >/dev/null || remote_result="rollback-failed"
    fi
    if [[ -n "$REMOTE_IMAGE" ]]; then
      echo "REMOTE_UPDATE_RESULT=$remote_result"
    fi
  fi
  exit "$status"
}
trap on_exit EXIT

if container_exists "$CONTAINER_NAME"; then
  wait_for_healthy "$CONTAINER_NAME" "$HEALTH_TIMEOUT_SECONDS" || {
    echo "错误：当前容器未通过就绪检查，停止部署以保留现有状态。" >&2
    exit 1
  }

  if docker exec "$CONTAINER_NAME" sh -c 'test -f /data/gateway.db'; then
    docker exec "$CONTAINER_NAME" dotnet EdgeGateway.WebApi.dll \
      --backup-db /data/gateway.db "/data/gateway.before-${BUILD_ID}.db"
  fi
  if docker exec "$CONTAINER_NAME" sh -c 'test -f /data/message-queue.db'; then
    docker exec "$CONTAINER_NAME" dotnet EdgeGateway.WebApi.dll \
      --backup-db /data/message-queue.db "/data/message-queue.before-${BUILD_ID}.db"
  fi

  if container_exists "$PREVIOUS_CONTAINER_NAME"; then
    docker container rm --force "$PREVIOUS_CONTAINER_NAME" >/dev/null
  fi

  docker stop --time "$STOP_GRACE_PERIOD_SECONDS" "$CONTAINER_NAME" >/dev/null
  old_container_stopped=true
  docker container rename "$CONTAINER_NAME" "$PREVIOUS_CONTAINER_NAME"
  old_container_moved=true
fi

DOCKER_RUN_ARGS=(run -d \
  --name "$CONTAINER_NAME" \
  --stop-timeout "$STOP_GRACE_PERIOD_SECONDS" \
  --restart unless-stopped \
  --label "mobai-edge-gateway.commit=$COMMIT" \
  --publish "$PORT:5000" \
  --env "ASPNETCORE_ENVIRONMENT=Production" \
  --env "ASPNETCORE_URLS=http://+:5000" \
  --env "Database__ConnectionString=Data Source=/data/gateway.db" \
  --env "DemoMode__Enabled=$DEMO_MODE_ENABLED" \
  --volume "$DATA_VOLUME:/data" \
  --volume "$OUTPUT_VOLUME:/app/output")
if [[ -n "${EDGE_GATEWAY_ENV_FILE:-}" && ! -f "$ENV_FILE" ]]; then
  echo "错误：EDGE_GATEWAY_ENV_FILE 指定的文件不存在：$ENV_FILE" >&2
  exit 1
fi
if [[ -f "$ENV_FILE" ]]; then
  DOCKER_RUN_ARGS+=(--env-file "$ENV_FILE")
fi
DOCKER_RUN_ARGS+=("$IMAGE_TAG")

if docker "${DOCKER_RUN_ARGS[@]}"; then
  new_container_started=true
else
  echo "错误：新版本容器启动失败。" >&2
  exit 1
fi

if ! wait_for_healthy "$CONTAINER_NAME" "$HEALTH_TIMEOUT_SECONDS"; then
  echo "新版本未通过就绪检查，最近容器日志：" >&2
  docker logs --tail 80 "$CONTAINER_NAME" >&2 || true
  exit 1
fi

docker image tag "$IMAGE_TAG" "${IMAGE_PREFIX}:latest"
old_container_moved=false
old_container_stopped=false
new_container_started=false
trap - EXIT

echo "部署完成。回滚版本保留在容器：$PREVIOUS_CONTAINER_NAME"
echo "访问地址：http://localhost:$PORT"
if [[ -n "$REMOTE_IMAGE" ]]; then
  echo "REMOTE_UPDATE_RESULT=applied"
fi
