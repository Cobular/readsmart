# syntax=docker/dockerfile:1
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.405-noble AS build
ARG TARGETARCH
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Readsmart/Readsmart.csproj src/Readsmart/
RUN dotnet restore src/Readsmart -a $TARGETARCH
COPY src/ src/
RUN dotnet publish src/Readsmart -a $TARGETARCH --no-restore -c Release --self-contained false -o /app \
 && mkdir /data

# On its own, so a code change doesn't fetch it again.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0.405-noble AS model
COPY scripts/fetch-model.sh /
RUN /fetch-model.sh /model

# No shell and no package manager. ONNX Runtime needs libstdc++, which this has.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled
ARG APP_VERSION=dev
# ONNX Runtime reports usage to Microsoft unless this is set before it loads. Setting it
# from C# is too late: native code doesn't see .NET's changes to the environment.
ENV ORT_DISABLE_TELEMETRY=1
ENV APP_VERSION=$APP_VERSION \
    ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_EnableDiagnostics=0 \
    Readsmart__DataDir=/data \
    Readsmart__Embedding__ModelDir=/model
WORKDIR /app
COPY --from=model /model /model
COPY --from=build /app .
COPY --from=build --chown=1654:1654 /data /data
LABEL org.opencontainers.image.title="readsmart" \
      org.opencontainers.image.description="Full-text and semantic search over Readwise, for Claude and the browser" \
      org.opencontainers.image.source="https://github.com/Cobular/readsmart" \
      org.opencontainers.image.licenses="MIT"
USER 1654:1654
EXPOSE 8080
ENTRYPOINT ["dotnet", "Readsmart.dll"]
