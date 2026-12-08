# syntax=docker/dockerfile:1
# Render Web Service settings:
#   Runtime: Docker
#   Root Directory: web
#   Dockerfile Path: Dockerfile

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY SuDoBot.Web/SuDoBot.Web.csproj SuDoBot.Web/
RUN dotnet restore SuDoBot.Web/SuDoBot.Web.csproj

COPY SuDoBot.Web/ SuDoBot.Web/
RUN dotnet publish SuDoBot.Web/SuDoBot.Web.csproj \
    --no-restore \
    --configuration Release \
    --output /app/publish \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

RUN mkdir -p /app/App_Data && chown -R app:app /app
COPY --from=build --chown=app:app /app/publish .

ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_RUNNING_IN_CONTAINER=true

USER app
EXPOSE 8080

ENTRYPOINT ["dotnet", "SuDoBot.Web.dll"]
