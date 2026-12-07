FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build

WORKDIR /src

COPY OzonAnalytics.Application/OzonAnalytics.Application.csproj OzonAnalytics.Application/
COPY OzonAnalytics.Infrastructure/OzonAnalytics.Infrastructure.csproj OzonAnalytics.Infrastructure/
COPY OzonAnalytics.Api/OzonAnalytics.Api.csproj OzonAnalytics.Api/
COPY OzonAnalytics.Domain/OzonAnalytics.Domain.csproj OzonAnalytics.Domain/



RUN dotnet restore ./OzonAnalytics.Api/OzonAnalytics.Api.csproj

COPY . .

RUN dotnet publish --no-restore --configuration Release --output /app/publish ./OzonAnalytics.Api/OzonAnalytics.Api.csproj

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*
WORKDIR /app

COPY --from=build /app/publish .

EXPOSE 8080

USER app

ENTRYPOINT [ "dotnet", "OzonAnalytics.Api.dll" ]

