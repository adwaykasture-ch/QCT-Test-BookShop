# Build stage
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Copy solution and project files
COPY BobsBookstoreClassic.sln ./
COPY app/Bookstore.Web/Bookstore.Web.csproj ./app/Bookstore.Web/
COPY app/Bookstore.Common/Bookstore.Common.csproj ./app/Bookstore.Common/
COPY app/Bookstore.Data/Bookstore.Data.csproj ./app/Bookstore.Data/
COPY app/Bookstore.Domain/Bookstore.Domain.csproj ./app/Bookstore.Domain/
COPY app/Bookstore.Cdk/Bookstore.Cdk.csproj ./app/Bookstore.Cdk/

# Restore dependencies
RUN dotnet restore BobsBookstoreClassic.sln

# Copy the rest of the source code
COPY . .

# Build the web application
WORKDIR /src/app/Bookstore.Web
RUN dotnet build Bookstore.Web.csproj -c Release -o /app/build

# Publish stage
FROM build AS publish
RUN dotnet publish Bookstore.Web.csproj -c Release -o /app/publish /p:UseAppHost=false

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

# Create non-root user
RUN groupadd -r appuser && useradd -r -g appuser appuser

# Copy published application
COPY --from=publish /app/publish .

# Set ownership
RUN chown -R appuser:appuser /app

# Switch to non-root user
USER appuser

# Expose port (default ASP.NET Core port)
EXPOSE 8080

# Health check
HEALTHCHECK --interval=30s --timeout=3s --start-period=10s --retries=3 \
  CMD curl -f http://localhost:8080/ || exit 1

# Set environment variables
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    ASPNETCORE_ENVIRONMENT=Production

# Entrypoint
ENTRYPOINT ["dotnet", "Bookstore.Web.dll"]