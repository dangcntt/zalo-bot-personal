FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY ZaloBotHSCB.csproj ./
RUN dotnet restore ZaloBotHSCB.csproj
COPY . ./
RUN dotnet publish ZaloBotHSCB.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl python3 \
    && curl -fsSL https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp -o /usr/local/bin/yt-dlp \
    && chmod a+rx /usr/local/bin/yt-dlp \
    && rm -rf /var/lib/apt/lists/*
ENV PORT=5220
EXPOSE 5220
COPY --from=build /app/publish ./
ENTRYPOINT ["dotnet", "ZaloBotHSCB.dll"]
