FROM python:3.13-alpine@sha256:9ef1a599f863231c3d91e941389bfdc4a2d6070557243d54df1a4e57015b960e AS base

FROM base AS release-amd64
ADD --checksum=sha256:bd8383e0eaf3e4ca2aa5628f91ed9456bc3392d26134a04e949f47d7ef3660c1 https://github.com/openai/codex/releases/download/rust-v0.169.1/codex-x86_64-unknown-linux-musl.tar.gz /release.tar.gz
RUN mkdir /release && tar -xzf /release.tar.gz -C /release && mv /release/codex-x86_64-unknown-linux-musl /codex

FROM base AS release-arm64
ADD --checksum=sha256:0a9cc7c7c6d0b83908069cf0ee6e502dcd987d5dcd23dc72eaa46c9c672c9ebf https://github.com/openai/codex/releases/download/rust-v0.169.1/codex-aarch64-unknown-linux-musl.tar.gz /release.tar.gz
RUN mkdir /release && tar -xzf /release.tar.gz -C /release && mv /release/codex-aarch64-unknown-linux-musl /codex

ARG TARGETARCH
FROM release-${TARGETARCH} AS release

FROM base
COPY --from=release /codex /opt/parley/codex
COPY relay.py config.toml models.json /opt/parley/
ENV HOME=/tmp PYTHONDONTWRITEBYTECODE=1
ENTRYPOINT ["/usr/local/bin/python3", "-I", "-B", "/opt/parley/relay.py"]
