FROM golang:1.24-bookworm AS build
RUN GOBIN=/out go install github.com/minio/minio@RELEASE.2025-10-15T17-29-55Z

FROM debian:bookworm-slim
RUN apt-get update \
    && apt-get install --yes --no-install-recommends curl ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && install -d -o 10001 /data
COPY --from=build /out/minio /usr/local/bin/minio
ENV HOME=/data
USER 10001
ENTRYPOINT ["/usr/local/bin/minio"]
