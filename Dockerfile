# syntax=docker/dockerfile:1
# Northflank Python Discord Bot service settings:
#   Build context: / (repository root)
#   Dockerfile path: /Dockerfile
#   Instances: 1 (single Discord Gateway session)
#   Public HTTP port: none required (uses internal container health check)

FROM python:3.11-slim AS builder

ENV PIP_DISABLE_PIP_VERSION_CHECK=1 \
    PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1

RUN apt-get update \
    && apt-get install -y --no-install-recommends git \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /build
COPY requirements.txt ./
RUN python -m venv /opt/venv \
    && /opt/venv/bin/pip install --no-cache-dir -r requirements.txt \
    && /opt/venv/bin/python -m pip check

FROM python:3.11-slim AS final

ENV PATH="/opt/venv/bin:$PATH" \
    PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PORT=8080

RUN groupadd --gid 10001 appuser \
    && useradd --uid 10001 --gid 10001 --create-home --shell /usr/sbin/nologin appuser

WORKDIR /app

COPY --from=builder /opt/venv /opt/venv
COPY main.py keep_alive.py ./
COPY cogs/ ./cogs/
COPY core/ ./core/
COPY util/ ./util/
COPY i18n/ ./i18n/
COPY scripts/ ./scripts/
COPY img/ ./img/
COPY json/ ./json/

RUN python -c "from util.json_state import ensure_json_templates; ensure_json_templates()" \
    && chown -R appuser:appuser /app

USER appuser

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD ["python", "-c", "import os, sys, urllib.request; port = int(os.environ.get('PORT', '8080')); resp = urllib.request.urlopen(f'http://127.0.0.1:{port}/', timeout=3); sys.exit(0 if resp.status == 200 else 1)"]

CMD ["python", "main.py"]
