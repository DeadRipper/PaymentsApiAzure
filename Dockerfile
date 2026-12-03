FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/PaymentsApi/PaymentsApi.csproj src/PaymentsApi/
RUN dotnet restore src/PaymentsApi/PaymentsApi.csproj
COPY src/PaymentsApi/ src/PaymentsApi/
RUN dotnet publish src/PaymentsApi/PaymentsApi.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "PaymentsApi.dll"]
