
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet restore src/GH.MailServer.Web/GH.MailServer.Web.csproj
RUN dotnet publish src/GH.MailServer.Web/GH.MailServer.Web.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
EXPOSE 80
ENTRYPOINT ["dotnet","GH.MailServer.Web.dll"]
