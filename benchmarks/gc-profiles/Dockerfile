FROM node:24-bookworm-slim@sha256:57701ab7c5e907b8a28c043c4ae5dad66156fc2016bc05602f07d688cf2c0202 AS node

FROM mcr.microsoft.com/dotnet/runtime:10.0@sha256:3060a8127b75c80630db14cd7387cab7edab7dd8f51468baf37e03f7aceda7f8

RUN apt-get update \
    && apt-get install -y --no-install-recommends time \
    && rm -rf /var/lib/apt/lists/*

COPY --from=node /usr/local/bin/node /usr/local/bin/node

RUN dotnet --info >/dev/null && node --version

USER app

CMD ["tail", "-f", "/dev/null"]
