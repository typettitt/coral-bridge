ARG BASE_IMAGE=ghcr.io/blakeblackshear/frigate@sha256:10f9d92e65d756e53b036b9cd32448e55ef16028e39ffac5bd66f76f2fe52c3a
FROM ${BASE_IMAGE}
ARG BASE_IMAGE
ARG FRIGATE_REVISION
ARG ADAPTER_SHA256
ARG DOCKERFILE_SHA256
ARG REMOVE_DEEPSTACK=false
LABEL org.opencontainers.image.base.name="${BASE_IMAGE}" \
      io.coralbridge.frigate.revision="${FRIGATE_REVISION}" \
      io.coralbridge.adapter.sha256="${ADAPTER_SHA256}" \
      io.coralbridge.dockerfile.sha256="${DOCKERFILE_SHA256}"
RUN if [ "$REMOVE_DEEPSTACK" = "true" ]; then \
      rm -f /opt/frigate/frigate/detectors/plugins/deepstack.py; \
      find /opt/frigate/frigate/detectors/plugins/__pycache__ -name 'deepstack.*' -delete 2>/dev/null || true; \
    fi
COPY coralbridge/__init__.py coralbridge/settings.py coralbridge/protocol.py coralbridge/transport.py coralbridge/runtime.py coralbridge/status.py /opt/frigate/coralbridge/
COPY coralbridge_plugin.py /opt/frigate/frigate/detectors/plugins/coralbridge.py
# Inherit the full upstream entrypoint, command and health check unchanged.
