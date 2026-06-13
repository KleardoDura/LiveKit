# ---- build ----
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Corporate TLS-inspection CA(s): if your network re-signs HTTPS (so `dotnet
# restore` fails with "unable to get local issuer certificate"), drop the proxy's
# root CA as one or more *.crt files into Communication/certs/. They get added to
# the system trust store here so restore can validate nuget.org. No-op when
# certs/ holds only the .gitkeep placeholder.
COPY certs/ /usr/local/share/ca-certificates/
RUN update-ca-certificates

COPY src/Communication.Api/Communication.Api.csproj src/Communication.Api/
RUN dotnet restore src/Communication.Api/Communication.Api.csproj
COPY . .
RUN dotnet publish src/Communication.Api/Communication.Api.csproj -c Release -o /app /p:UseAppHost=false

# ---- runtime ----
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
# ffmpeg is required: the compositing worker runs in-process in this same app.
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
# Listen on :3000 to match docker-compose (7001:3000) and the LiveKit webhook URL.
ENV ASPNETCORE_URLS=http://+:3000
EXPOSE 3000
ENTRYPOINT ["dotnet", "Communication.Api.dll"]
