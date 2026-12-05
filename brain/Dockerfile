# Jarvis brain: offline skills (no AI) + Claude Code CLI only for "granted" fallbacks.
FROM python:3.13-slim-trixie
ARG CLAUDE_CODE_VERSION=2.1.326
RUN apt-get update && apt-get install -y --no-install-recommends curl nodejs npm ca-certificates && rm -rf /var/lib/apt/lists/* \
 && npm install -g --no-fund --no-audit @anthropic-ai/claude-code@${CLAUDE_CODE_VERSION} && npm cache clean --force
RUN pip install --no-cache-dir fastapi==0.163.2 uvicorn==0.54.0 httpx==0.28.1 rapidfuzz==3.14.6 python-multipart==0.0.34
WORKDIR /srv
COPY app /srv/app
COPY static /srv/static
ENV PYTHONUNBUFFERED=1 JARVIS_DATA=/data
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s CMD curl -fsS http://127.0.0.1:8080/healthz >/dev/null || exit 1
CMD ["uvicorn", "app.main:app", "--host", "0.0.0.0", "--port", "8080", "--proxy-headers", "--forwarded-allow-ips", "*"]
