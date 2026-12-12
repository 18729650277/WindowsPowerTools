using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace WindowsPowerTools.Services
{
    /// <summary>
    /// 驱动能力目录：反射 <see cref="DriverClient"/> 的公开静态方法，自动生成 AI 可调用的驱动操作。
    /// 以后在 DriverClient 新增公开静态方法会自动出现在目录中，无需再修改 AI 相关代码。
    /// </summary>
    internal static class DriverToolCatalog
    {
        internal sealed class DriverOperation
        {
            public DriverOperation(MethodInfo method)
            {
                Method = method;
            }

            public MethodInfo Method { get; }

            public string Name => Method.Name;
        }

        private static readonly Lazy<List<DriverOperation>> OperationList =
            new(BuildOperations);

        public static IReadOnlyList<DriverOperation> Operations => OperationList.Value;

        /// <summary>全部可用的驱动操作名。</summary>
        public static string[] GetOperationNames() =>
            Operations.Select(operation => operation.Name).ToArray();

        private static List<DriverOperation> BuildOperations()
        {
            return typeof(DriverClient)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(method => method.DeclaringType == typeof(DriverClient))
                .Where(method => !method.IsGenericMethodDefinition)
                .OrderBy(method => method.Name, StringComparer.Ordinal)
                .Select(method => new DriverOperation(method))
                .ToList();
        }

        /// <summary>生成给模型看的操作清单（参数、返回值与枚举取值）。</summary>
        public static string BuildDescription()
        {
            var builder = new StringBuilder();
            builder.AppendLine(
                "直接调用内核驱动。op 为操作名，params 为参数对象（键为下列参数名）。");
            builder.AppendLine("可用操作：");

            foreach (DriverOperation operation in Operations)
            {
                ParameterInfo[] parameters = operation.Method.GetParameters();
                builder.Append("- ").Append(operation.Name).Append('(');

                for (int index = 0; index < parameters.Length; index++)
                {
                    if (index > 0)
                    {
                        builder.Append(", ");
                    }

                    ParameterInfo parameter = parameters[index];
                    builder.Append(TypeName(parameter.ParameterType))
                        .Append(' ')
                        .Append(parameter.Name);

                    if (parameter.IsOut)
                    {
                        builder.Append(" [输出]");
                    }
                    else if (parameter.HasDefaultValue)
                    {
                        builder.Append(" [可选]");
                    }
                }

                builder.Append(") → ")
                    .Append(TypeName(operation.Method.ReturnType))
                    .AppendLine();
            }

            string[] enums = Operations
                .SelectMany(operation => operation.Method.GetParameters())
                .Select(parameter => parameter.ParameterType)
                .Where(type => type.IsEnum)
                .Distinct()
                .Select(type => type.Name + ": " + string.Join(
                    ", ",
                    Enum.GetValues(type)
                        .Cast<object>()
                        .Select(value => value + "=" +
                            Convert.ToInt64(value, CultureInfo.InvariantCulture))))
                .ToArray();

            if (enums.Length > 0)
            {
                builder.AppendLine("枚举取值：");
                foreach (string item in enums)
                {
                    builder.AppendLine("- " + item);
                }
            }

            builder.AppendLine(
                "byte[] 参数用十六进制字符串传入（如 \"90 90 CC\"）；nint 参数传地址数值。");
            return builder.ToString().TrimEnd();
        }

        /// <summary>执行指定操作，返回是否成功与可读结果。</summary>
        public static async Task<(bool Success, string Text)> InvokeAsync(
            string operationName, JsonObject? arguments)
        {
            DriverOperation? operation = Operations.FirstOrDefault(
                item => string.Equals(
                    item.Name, operationName, StringComparison.OrdinalIgnoreCase));

            if (operation is null)
            {
                return (false, string.Format(
                    Localization.T("AiDriverCallUnknown"), operationName));
            }

            ParameterInfo[] parameters = operation.Method.GetParameters();
            var values = new object?[parameters.Length];

            for (int index = 0; index < parameters.Length; index++)
            {
                ParameterInfo parameter = parameters[index];
                string name = parameter.Name ?? "arg" + index;

                if (parameter.IsOut)
                {
                    // out 参数由被调用方赋值，执行后再读回
                    continue;
                }

                JsonNode? node = arguments?[name];
                if (node is null)
                {
                    if (parameter.HasDefaultValue)
                    {
                        values[index] = parameter.DefaultValue;
                        continue;
                    }

                    return (false, string.Format(
                        Localization.T("AiDriverCallParamMissing"), name));
                }

                if (!TryConvert(node, parameter.ParameterType, out object? value))
                {
                    return (false, string.Format(
                        Localization.T("AiDriverCallParamInvalid"),
                        name,
                        TypeName(parameter.ParameterType)));
                }

                values[index] = value;
            }

            object? result;
            try
            {
                result = await Task.Run(() => InvokeOperation(operation.Method, values));
            }
            catch (Exception ex)
            {
                return (false, string.Format(
                    Localization.T("AiDriverCallFailed"), ex.Message));
            }

            var builder = new StringBuilder();
            builder.AppendLine(string.Format(Localization.T("AiDriverCallDone"), operation.Name));

            if (operation.Method.ReturnType != typeof(void))
            {
                builder.AppendLine("返回值：" + FormatValue(result));
            }

            for (int index = 0; index < parameters.Length; index++)
            {
                if (!parameters[index].IsOut)
                {
                    continue;
                }

                builder.Append(parameters[index].Name)
                    .Append(" = ")
                    .AppendLine(FormatValue(values[index]));
            }

            bool success = result is not DriverCallState state
                || state == DriverCallState.Success;

            if (!success)
            {
                builder.AppendLine(string.Format(Localization.T("AiDriverCallState"), result));
            }

            return (success, builder.ToString().TrimEnd());
        }

        private static object? InvokeOperation(MethodInfo method, object?[] values)
        {
            try
            {
                object? result = method.Invoke(null, values);

                if (result is Task task)
                {
                    task.GetAwaiter().GetResult();
                    return task.GetType().GetProperty("Result")?.GetValue(task);
                }

                return result;
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                throw ex.InnerException;
            }
        }

        private static bool TryConvert(JsonNode node, Type type, out object? value)
        {
            value = null;
            Type target = Nullable.GetUnderlyingType(type) ?? type;

            if (target.IsEnum)
            {
                string text = node.ToString().Trim();
                if (TryParseNumberText(text, out decimal numeric))
                {
                    value = Enum.ToObject(target, (long)numeric);
                    return true;
                }

                return Enum.TryParse(target, text, ignoreCase: true, out value);
            }

            if (target == typeof(string))
            {
                value = node is JsonValue stringValue
                    && stringValue.TryGetValue(out string? text)
                        ? text
                        : node.ToString();
                return true;
            }

            if (target == typeof(bool))
            {
                if (node is JsonValue boolValue && boolValue.TryGetValue(out bool flag))
                {
                    value = flag;
                    return true;
                }

                string text = node.ToString().Trim();
                if (text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase))
                {
                    value = true;
                    return true;
                }

                if (text == "0" || text.Equals("false", StringComparison.OrdinalIgnoreCase))
                {
                    value = false;
                    return true;
                }

                return false;
            }

            if (target == typeof(byte[]))
            {
                if (!AiService.TryParseHexBytes(node.ToString(), out byte[] data))
                {
                    return false;
                }

                value = data;
                return true;
            }

            if (target == typeof(string[]))
            {
                if (node is not JsonArray array)
                {
                    return false;
                }

                value = array
                    .Select(item => item?.ToString() ?? string.Empty)
                    .ToArray();
                return true;
            }

            if (target == typeof(nint) || target == typeof(nuint))
            {
                if (!TryParseNumberText(node.ToString(), out decimal pointer))
                {
                    return false;
                }

                try
                {
                    value = target == typeof(nint)
                        ? (nint)(long)pointer
                        : (nuint)(ulong)pointer;
                    return true;
                }
                catch (OverflowException)
                {
                    return false;
                }
            }

            if (TryParseNumberText(node.ToString(), out decimal number))
            {
                try
                {
                    value = Convert.ChangeType(number, target, CultureInfo.InvariantCulture);
                    return true;
                }
                catch (Exception ex) when (ex is OverflowException or InvalidCastException)
                {
                    return false;
                }
            }

            return false;
        }

        private static bool TryParseNumberText(string text, out decimal number)
        {
            text = text.Trim();
            number = 0;

            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                if (!ulong.TryParse(
                        text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hex))
                {
                    return false;
                }

                number = hex;
                return true;
            }

            return decimal.TryParse(
                text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number);
        }

        private static string FormatValue(object? value)
        {
            switch (value)
            {
                case null:
                    return "null";

                case byte[] bytes:
                    return $"byte[{bytes.Length}] {FormatBytes(bytes)}";

                case string text:
                    return text;

                case bool flag:
                    return flag ? "true" : "false";

                case Enum enumValue:
                    return enumValue + " (" +
                        Convert.ToInt64(enumValue, CultureInfo.InvariantCulture) + ")";

                case nint pointer:
                    return $"0x{pointer:X}";

                case IEnumerable sequence:
                    try
                    {
                        string json = JsonSerializer.Serialize(value);
                        return json.Length > 2000 ? json[..2000] + " …" : json;
                    }
                    catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
                    {
                        return value.ToString() ?? "null";
                    }

                default:
                    return value.ToString() ?? "null";
            }
        }

        private static string FormatBytes(byte[] bytes)
        {
            int count = Math.Min(bytes.Length, 256);
            var builder = new StringBuilder(count * 3);

            for (int index = 0; index < count; index++)
            {
                if (index > 0)
                {
                    builder.Append(' ');
                }

                builder.Append(bytes[index].ToString("X2"));
            }

            if (bytes.Length > count)
            {
                builder.Append(" …");
            }

            return builder.ToString();
        }

        private static string TypeName(Type type)
        {
            Type target = Nullable.GetUnderlyingType(type) ?? type;

            if (target == typeof(void))
            {
                return "void";
            }

            if (target == typeof(byte[]))
            {
                return "byte[]";
            }

            if (target.IsGenericType)
            {
                string name = target.Name;
                int tick = name.IndexOf('`');
                if (tick > 0)
                {
                    name = name[..tick];
                }

                return name + "<" +
                    string.Join(", ", target.GetGenericArguments().Select(TypeName)) + ">";
            }

            return target.Name;
        }
    }
}
