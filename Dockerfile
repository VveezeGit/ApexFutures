FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ApexFutures.csproj ./
RUN dotnet restore ApexFutures.csproj
COPY . ./
RUN dotnet publish ApexFutures.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_URLS=http://0.0.0.0:10000
ENV PORT=10000
EXPOSE 10000
ENTRYPOINT ["dotnet", "ApexFutures.dll"]
