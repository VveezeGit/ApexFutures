FROM ://microsoft.com AS build
WORKDIR /src
COPY ApexFutures.csproj ./
RUN dotnet restore ApexFutures.csproj
COPY . ./
RUN dotnet publish ApexFutures.csproj -c Release -o /app/publish --no-restore

FROM ://microsoft.com
WORKDIR /app
COPY --from=build /app/publish ./
ENV ASPNETCORE_URLS=http://0.0.0
EXPOSE 10000
ENTRYPOINT ["dotnet", "ApexFutures.dll"]
