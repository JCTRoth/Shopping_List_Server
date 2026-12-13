# syntax=docker/dockerfile:1

# The build stage always runs on the *host* architecture ($BUILDPLATFORM) and
# cross-publishes for the image architecture ($TARGETARCH). Running the .NET SDK
# under QEMU emulation (e.g. building linux/amd64 on an Apple Silicon Mac) is
# extremely memory hungry and typically dies with:
#   Out of memory.
#   qemu: uncaught target signal 6 (Aborted) - core dumped
# Building natively avoids the emulator entirely and is much faster.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build-env
ARG TARGETARCH
WORKDIR /app

ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1

# ${TARGETARCH:+-a "$TARGETARCH"} is a no-op when TARGETARCH is unset (plain
# `docker build`), and pins the target RID when buildx provides it.
COPY WebApi.csproj ./
RUN dotnet restore WebApi.csproj ${TARGETARCH:+-a "$TARGETARCH"}

COPY . ./
RUN dotnet publish WebApi.csproj -c Release -o out ${TARGETARCH:+-a "$TARGETARCH"}

FROM mcr.microsoft.com/dotnet/aspnet:11.0
WORKDIR /app
COPY --from=build-env /app/out .

# User data, including profile pictures, lives in PostgreSQL. The container
# itself is stateless and needs no volume. Apple/Firebase credentials are
# excluded from the build context and must be mounted at runtime when enabled.

# The app listens on port 5678. The --urls entrypoint argument is the single
# authority for the port (it wins over ASPNETCORE_URLS and UseUrls()), so do
# not re-declare the URL in environment variables in deployments.
EXPOSE 5678

ENTRYPOINT ["dotnet", "ShoppingListServer.dll", "--urls", "http://0.0.0.0:5678"]

