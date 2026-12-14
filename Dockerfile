FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:8.0@sha256:1b955f179b02df4f0eb5fadedaa898cbe44d620a64aab52eec72c8e91d1355b5 AS build
ARG TARGETARCH
WORKDIR /src
COPY . .
RUN dotnet publish server/OpenPak.Server.Host -c Release -r linux-$TARGETARCH \
        --self-contained false -o /out

FROM mcr.microsoft.com/dotnet/runtime:8.0@sha256:21b0f8ba67bef2f121781d17a8e21956aeaa2d8da8e4b5db0da1ea8f91e2b6a1
WORKDIR /app
# /app must be writable by the runtime user: the host writes openpak.server.json beside the DLLs when it is absent.
RUN chown 65532:65532 /app
# No RUN in this stage: the image assembles by copy alone, so cross-arch builds need no emulation.
COPY --from=build --chown=65532:65532 /out /app
USER 65532:65532
ENTRYPOINT ["dotnet", "/app/OpenPak.Server.Host.dll"]
