using System.Text.Json;

namespace EnrollmentService.Http;

public static class HttpPayloadHelper
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> DpcCreateAllowedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "student_id", "group_id", "request_id", "enrollment_id"
    };

    private static readonly HashSet<string> WebLoginAllowedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "login", "username", "email", "user_id", "password"
    };

    public static bool ContainsNulChar(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                string? str = element.GetString();
                return str != null && str.Contains('\0');
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (prop.Name.Contains('\0') || ContainsNulChar(prop.Value))
                    {
                        return true;
                    }
                }
                return false;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    if (ContainsNulChar(item))
                    {
                        return true;
                    }
                }
                return false;
            default:
                return false;
        }
    }

    public static async Task<(T? Dto, IResult? ErrorResult)> ReadAndValidateAsync<T>(
        HttpContext context,
        ServiceOptions opts) where T : class
    {
        using var reader = new StreamReader(context.Request.Body);
        string rawBody = await reader.ReadToEndAsync(context.RequestAborted);

        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return (null, ProblemDetailsMapper.CreateProblemResult(
                context, opts,
                StatusCodes.Status400BadRequest,
                "Порожнє тіло запиту",
                "Тіло HTTP-запиту є порожнім. Очікується JSON-об'єкт.",
                "empty_request_body"));
        }

        string? forbiddenFieldType = null;
        string? unknownFieldName = null;
        string? invalidTypeFieldName = null;

        // 1. Перевірка синтаксичної коректності JSON (Синтаксична помилка -> 400 Bad Request)
        // та відповідності структури JSON-об'єкта схемі OpenAPI (Невідповідність схемі -> 422 Unprocessable Entity)
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, ProblemDetailsMapper.CreateProblemResult(
                    context, opts,
                    StatusCodes.Status422UnprocessableEntity,
                    "Некоректний тип кореневого JSON",
                    "Тіло запиту є валідним JSON, але не відповідає схемі: очікується кореневий JSON-об'єкт.",
                    "invalid_json_type"));
            }

            if (ContainsNulChar(doc.RootElement))
            {
                return (null, ProblemDetailsMapper.CreateProblemResult(
                    context, opts,
                    StatusCodes.Status422UnprocessableEntity,
                    "Некоректний символ у JSON",
                    "Текстові поля запиту не можуть містити NUL-символ (\\u0000).",
                    "invalid_character"));
            }

            if (typeof(T) == typeof(CreateWebEnrollmentDto) || typeof(T) == typeof(PatchWebEnrollmentDto))
            {
                bool isCreateDto = typeof(T) == typeof(CreateWebEnrollmentDto);
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "student_id", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(prop.Name, "owner_id", StringComparison.OrdinalIgnoreCase))
                    {
                        forbiddenFieldType ??= "owner_in_body_forbidden";
                    }
                    else if (string.Equals(prop.Name, "status", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(prop.Name, "version", StringComparison.OrdinalIgnoreCase))
                    {
                        forbiddenFieldType = "protected_field_modification_forbidden";
                    }
                    else if (string.Equals(prop.Name, "group_id", StringComparison.OrdinalIgnoreCase))
                    {
                        if (prop.Value.ValueKind != JsonValueKind.String)
                        {
                            invalidTypeFieldName ??= prop.Name;
                        }
                    }
                    else if (isCreateDto && string.Equals(prop.Name, "second_choice_group_id", StringComparison.OrdinalIgnoreCase))
                    {
                        if (prop.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                        {
                            invalidTypeFieldName ??= prop.Name;
                        }
                    }
                    else
                    {
                        unknownFieldName ??= prop.Name;
                    }
                }
            }
            else if (typeof(T) == typeof(CreateSecondChoiceRequestDto))
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, "primary_group_id", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(prop.Name, "second_choice_group_id", StringComparison.OrdinalIgnoreCase))
                    {
                        if (prop.Value.ValueKind != JsonValueKind.String)
                        {
                            invalidTypeFieldName ??= prop.Name;
                        }
                    }
                    else if (string.Equals(prop.Name, "primary_enrollment_id", StringComparison.OrdinalIgnoreCase))
                    {
                        if (prop.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                        {
                            invalidTypeFieldName ??= prop.Name;
                        }
                    }
                    else
                    {
                        unknownFieldName ??= prop.Name;
                    }
                }
            }
            else if (typeof(T) == typeof(CreateEnrollmentRequestDto))
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!DpcCreateAllowedFields.Contains(prop.Name))
                    {
                        unknownFieldName ??= prop.Name;
                        continue;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        invalidTypeFieldName ??= prop.Name;
                    }
                }
            }
            else if (typeof(T) == typeof(WebLoginRequestDto))
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (!WebLoginAllowedFields.Contains(prop.Name))
                    {
                        unknownFieldName ??= prop.Name;
                        continue;
                    }

                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        invalidTypeFieldName ??= prop.Name;
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            return (null, ProblemDetailsMapper.CreateProblemResult(
                context, opts,
                StatusCodes.Status400BadRequest,
                "Синтаксична помилка JSON",
                $"Неможливо розібрати синтаксис JSON: {ex.Message}",
                "invalid_json_syntax"));
        }

        if (forbiddenFieldType != null)
        {
            return (null, ProblemDetailsMapper.CreateProblemResult(
                context, opts,
                StatusCodes.Status422UnprocessableEntity,
                "Заборонено змінювати захищені поля запису",
                "Поля student_id, owner_id, status та version не можна задавати або змінювати у тілі запиту. Власник визначається токеном автентифікації.",
                forbiddenFieldType));
        }

        if (unknownFieldName != null)
        {
            return (null, ProblemDetailsMapper.CreateProblemResult(
                context, opts,
                StatusCodes.Status422UnprocessableEntity,
                "Невідоме поле у тілі запиту",
                $"Поле '{unknownFieldName}' не передбачене схемою запиту OpenAPI.",
                "unknown_field"));
        }

        if (invalidTypeFieldName != null)
        {
            return (null, ProblemDetailsMapper.CreateProblemResult(
                context, opts,
                StatusCodes.Status422UnprocessableEntity,
                "Некоректний тип поля у JSON",
                $"Поле '{invalidTypeFieldName}' має бути непорожнім рядком відповідно до схеми OpenAPI.",
                "invalid_field_type"));
        }

        // 2. Десеріалізація та валідація типів полів (Помилка типу або структури -> 422 Unprocessable Entity)
        T? dto;
        try
        {
            dto = JsonSerializer.Deserialize<T>(rawBody, JsonOptions);
        }
        catch (JsonException ex)
        {
            return (null, ProblemDetailsMapper.CreateProblemResult(
                context, opts,
                StatusCodes.Status422UnprocessableEntity,
                "Некоректний тип поля у JSON",
                $"Значення поля не відповідає очікуваному типу схеми: {ex.Message}",
                "invalid_field_type"));
        }

        if (dto == null)
        {
            return (null, ProblemDetailsMapper.CreateProblemResult(
                context, opts,
                StatusCodes.Status422UnprocessableEntity,
                "Некоректний формат даних",
                "JSON розібрано як порожній об'єкт.",
                "invalid_field_type"));
        }

        // Семантична валідація обов'язкових полів: 422 Unprocessable Content
        if (dto is CreateEnrollmentRequestDto dpcDto)
        {
            if (string.IsNullOrWhiteSpace(dpcDto.StudentId) || string.IsNullOrWhiteSpace(dpcDto.GroupId))
            {
                return (null, ProblemDetailsMapper.CreateProblemResult(
                    context, opts,
                    StatusCodes.Status422UnprocessableEntity,
                    "Помилка валідації полів запиту",
                    "Поля student_id та group_id є обов'язковими для створення заявки.",
                    "missing_required_fields"));
            }
        }
        else if (dto is CreateWebEnrollmentDto webDto)
        {
            if (!string.IsNullOrWhiteSpace(webDto.StudentId) ||
                !string.IsNullOrWhiteSpace(webDto.Status) ||
                webDto.Version.HasValue)
            {
                return (null, ProblemDetailsMapper.CreateProblemResult(
                    context, opts,
                    StatusCodes.Status422UnprocessableEntity,
                    "Заборонено передавати захищені поля у тілі запиту",
                    "Поля student_id, status та version визначаються сервером і не приймаються від клієнта.",
                    "protected_field_modification_forbidden"));
            }

            if (string.IsNullOrWhiteSpace(webDto.GroupId))
            {
                return (null, ProblemDetailsMapper.CreateProblemResult(
                    context, opts,
                    StatusCodes.Status422UnprocessableEntity,
                    "Помилка валідації полів запиту",
                    "Поле group_id є обов'язковим для запису на дисципліну.",
                    "missing_required_fields"));
            }
        }
        else if (dto is PatchWebEnrollmentDto patchDto)
        {
            if (!string.IsNullOrWhiteSpace(patchDto.StudentId) ||
                !string.IsNullOrWhiteSpace(patchDto.Status) ||
                patchDto.Version.HasValue)
            {
                return (null, ProblemDetailsMapper.CreateProblemResult(
                    context, opts,
                    StatusCodes.Status422UnprocessableEntity,
                    "Заборонено змінювати захищені поля запису",
                    "Поля student_id, status та version не підлягають зміні через PATCH.",
                    "protected_field_modification_forbidden"));
            }

            if (string.IsNullOrWhiteSpace(patchDto.GroupId))
            {
                return (null, ProblemDetailsMapper.CreateProblemResult(
                    context, opts,
                    StatusCodes.Status422UnprocessableEntity,
                    "Помилка валідації полів запиту",
                    "Поле group_id є обов'язковим для зміни групи запису.",
                    "missing_required_fields"));
            }
        }

        return (dto, null);
    }

    public static async Task<(T? Dto, IResult? ErrorResult, string CanonicalBody)> ReadAndValidateOptionalObjectAsync<T>(
        HttpContext context,
        ServiceOptions opts,
        IReadOnlySet<string>? allowedProperties = null,
        IReadOnlySet<string>? stringOnlyProperties = null)
    {
        using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
        string rawBody = await reader.ReadToEndAsync(context.RequestAborted);
        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return (default, null, string.Empty);
        }

        string canonicalBody;
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (default, ProblemDetailsMapper.CreateProblemResult(
                    context, opts,
                    StatusCodes.Status422UnprocessableEntity,
                    "Некоректний тип кореневого JSON",
                    "Тіло запиту має бути JSON-об'єктом або порожнім.",
                    "invalid_json_type"), string.Empty);
            }

            if (ContainsNulChar(doc.RootElement))
            {
                return (default, ProblemDetailsMapper.CreateProblemResult(
                    context, opts,
                    StatusCodes.Status422UnprocessableEntity,
                    "Некоректний символ у JSON",
                    "Текстові поля запиту не можуть містити NUL-символ (\\u0000).",
                    "invalid_character"), string.Empty);
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (allowedProperties != null && !allowedProperties.Contains(prop.Name))
                {
                    return (default, ProblemDetailsMapper.CreateProblemResult(
                        context, opts,
                        StatusCodes.Status422UnprocessableEntity,
                        "Невідоме поле у тілі запиту",
                        $"Поле '{prop.Name}' не передбачене схемою запиту OpenAPI.",
                        "unknown_field"), string.Empty);
                }

                if (stringOnlyProperties != null &&
                    stringOnlyProperties.Contains(prop.Name) &&
                    prop.Value.ValueKind != JsonValueKind.String)
                {
                    return (default, ProblemDetailsMapper.CreateProblemResult(
                        context, opts,
                        StatusCodes.Status422UnprocessableEntity,
                        "Некоректний тип поля у JSON",
                        $"Поле '{prop.Name}' має бути рядком відповідно до схеми OpenAPI.",
                        "invalid_field_type"), string.Empty);
                }
            }

            canonicalBody = doc.RootElement.EnumerateObject().Any()
                ? doc.RootElement.GetRawText()
                : string.Empty;
        }
        catch (JsonException ex)
        {
            return (default, ProblemDetailsMapper.CreateProblemResult(
                context, opts,
                StatusCodes.Status400BadRequest,
                "Синтаксична помилка JSON",
                $"Неможливо розібрати синтаксис JSON: {ex.Message}",
                "invalid_json_syntax"), string.Empty);
        }

        if (typeof(T) == typeof(JsonElement))
        {
            return (default, null, canonicalBody);
        }

        try
        {
            var dto = JsonSerializer.Deserialize<T>(rawBody, JsonOptions);
            return (dto, null, canonicalBody);
        }
        catch (JsonException ex)
        {
            return (default, ProblemDetailsMapper.CreateProblemResult(
                context, opts,
                StatusCodes.Status422UnprocessableEntity,
                "Некоректний тип поля у JSON",
                $"Значення поля не відповідає очікуваному типу схеми: {ex.Message}",
                "invalid_field_type"), string.Empty);
        }
    }
}
