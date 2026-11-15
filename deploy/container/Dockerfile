FROM mcr.microsoft.com/dotnet/aspnet@sha256:4b8a4aa9ede33b3a99dfe48c6155ccdad29fe3e840adc15b8b8ad7866a5d7153
ARG VERSION
ARG REVISION
LABEL org.opencontainers.image.source="https://github.com/kf6kjg/Anaximander2" \
      org.opencontainers.image.licenses="MIT" \
      org.opencontainers.image.version="$VERSION" \
      org.opencontainers.image.revision="$REVISION"
COPY Anaximander/ /app/
COPY container-log4net.config /app/container-log4net.config
RUN mkdir /data && chown app:app /data
WORKDIR /data
USER app
ENV ANAX__Startup__ServerMode=true \
    ANAX__Server__ListenAddress=0.0.0.0 \
    ANAX__Server__Port=8080 \
    ANAX__Folders__MapTilePath=/data/maps
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=5s --start-period=30m --retries=3 \
    CMD ["dotnet", "/app/Anaximander.dll", "--health-check"]
STOPSIGNAL SIGTERM
ENTRYPOINT ["dotnet", "/app/Anaximander.dll"]
CMD ["--config", "/config/Anaximander.toml", "--log-config", "/app/container-log4net.config"]
