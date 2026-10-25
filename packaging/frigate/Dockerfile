ARG BASE_IMAGE=ghcr.io/blakeblackshear/frigate@sha256:1cafb6ebbaff0aaf275cc3f31951bcf7e29f3989f18a10ba9565091367d8736c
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
