using OzonAnalytics.Application.Exceptions;
using Polly.Timeout;
using System.Text.Json;

namespace OzonAnalytics.Infrastructure.Middleware
{
    public class ExceptionHandlingMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<ExceptionHandlingMiddleware> _logger;

        public ExceptionHandlingMiddleware(RequestDelegate next, ILogger<ExceptionHandlingMiddleware> logger)
        {
            _next = next;
            _logger = logger;
        }
        private int GetStatusCode(Exception exc, HttpContext context)
        {
            switch (exc)
            {
                case BadRequestException: return StatusCodes.Status400BadRequest;
                case ForbiddenException: return StatusCodes.Status403Forbidden;
                case NotFoundException: return StatusCodes.Status404NotFound;
                case UnauthorizedException: return StatusCodes.Status401Unauthorized;
                case ConflictException: return StatusCodes.Status409Conflict;
                case UserRegistrationException: return StatusCodes.Status500InternalServerError;
                case ValidationException: return StatusCodes.Status400BadRequest;
                case TooManyRequestsException: return StatusCodes.Status429TooManyRequests;
                case OperationCanceledException: if (context.RequestAborted.IsCancellationRequested) return StatusCodes.Status499ClientClosedRequest; else return StatusCodes.Status500InternalServerError;
                case OzonApiException { StatusCode: 429 or >= 500 }: return StatusCodes.Status503ServiceUnavailable;
                case OzonApiException: return StatusCodes.Status502BadGateway;
                case TimeoutRejectedException: return StatusCodes.Status504GatewayTimeout;
                default: return StatusCodes.Status500InternalServerError;
            }

        }
        public async Task Invoke(HttpContext context)
        {
            try
            {
                await _next(context);
            }
            catch (Exception exc)
            {
                int statusCode = GetStatusCode(exc, context);
                switch (statusCode)
                {
                    case 499:
                        _logger.LogInformation("Клиент закрыл соединение");
                        return;
                    case >= 400 and < 499:
                        _logger.LogWarning(
                            "Предупреждение: " +
                            "Метод: {Method}, " +
                            "Путь: {Path}, " +
                            "Статус код: {statusCode}, " +
                            "Сообщение: {Message}",
                            context.Request.Method,
                            context.Request.Path,
                            statusCode, exc.Message);
                        break;
                    case >= 502 and <= 504:
                        _logger.LogWarning(
                            exc,
                            "Предупреждение: " +
                            "Метод: {Method}, " +
                            "Путь: {Path}, " +
                            "Статус код: {statusCode}",
                            context.Request.Method,
                            context.Request.Path,
                            statusCode);
                        break;
                    default:
                        _logger.LogError(
                            exc,
                            "Внутренняя ошибка сервера: " +
                            "Метод: {Method}, " +
                            "Путь: {Path}",
                            context.Request.Method,
                            context.Request.Path);
                        break;
                }
                if (context.Response.HasStarted) return;
                if (exc is OzonApiException { StatusCode: 429 }) context.Response.Headers.RetryAfter = "30";
                context.Response.ContentType = "application/json";
                context.Response.StatusCode = statusCode;
                var message = statusCode == 500 ? "Внутренняя ошибка сервера, попробуйте позже" : exc.Message;
                var response = new
                {
                    message
                };

                await context.Response.WriteAsync(JsonSerializer.Serialize(response));
            }
        }
    }
}
