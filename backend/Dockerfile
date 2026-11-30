# syntax=docker/dockerfile:1

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src

# Restore using csproj layers only for fast Docker rebuilds
COPY SARE.sln ./
COPY SARE.Domain/SARE.Domain.csproj SARE.Domain/
COPY SARE.Application/SARE.Application.csproj SARE.Application/
COPY SARE.Infrastructure/SARE.Infrastructure.csproj SARE.Infrastructure/
COPY SARE.Api/SARE.Api.csproj SARE.Api/

RUN ARCH=$([ "$TARGETARCH" = "arm64" ] && echo "arm64" || echo "x64") \
    && dotnet restore SARE.Api/SARE.Api.csproj -a "$ARCH"

# Copy source code and publish
COPY SARE.Domain/ SARE.Domain/
COPY SARE.Application/ SARE.Application/
COPY SARE.Infrastructure/ SARE.Infrastructure/
COPY SARE.Api/ SARE.Api/

RUN ARCH=$([ "$TARGETARCH" = "arm64" ] && echo "arm64" || echo "x64") \
    && dotnet publish SARE.Api/SARE.Api.csproj -c Release -a "$ARCH" -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

USER root
RUN mkdir -p /app/data/product-images \
    && chown -R app:app /app/data

USER app
COPY --from=build --chown=app:app /app/publish .

ENV ASPNETCORE_URLS=http://+:8080 \
    ProductImages__StoragePath=/app/data/product-images

EXPOSE 8080

HEALTHCHECK --interval=15s --timeout=5s --start-period=20s --retries=5 \
    CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health HTTP/1.1\\r\\nHost: localhost\\r\\nConnection: close\\r\\n\\r\\n' >&3 && grep -q '200 OK' <&3"]

ENTRYPOINT ["dotnet", "SARE.Api.dll"]
