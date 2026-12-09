using System.Collections;
using System.Data;
using System.Data.Common;
using System.Reflection;
using System.Security.Principal;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Win32.SafeHandles;

namespace Clayzor.Lib.DALC;

/// <summary>
/// Менеджер подключения к SQL Server через Dapper.
/// Управляет ленивым открытием <see cref="DbConnection"/> и предоставляет методы для выполнения запросов.
/// Регистрируется как Scoped (одно подключение на circuit в Blazor Server, на HTTP-запрос в ASP.NET Core).
/// При возникновении <see cref="SqlException"/> автоматически передаёт ошибку в <see cref="ISqlErrorHandler"/>.
/// </summary>
public class DbManager : IDisposable
{
    private readonly string _connectionString;
    private readonly ISqlErrorHandler? _errorHandler;
    private readonly Func<DbConnection> _connectionFactory;
    private readonly IImpersonationExecutor _impersonationExecutor;
    private readonly Func<Task<WindowsIdentity?>>? _asyncImpersonationIdentityResolver;
    private readonly string? _resourceDataSource;
    private readonly string? _documentDataSource;
    private DbConnection? _connection;

    internal interface IImpersonationExecutor
    {
        Task<T> RunAsync<T>(SafeAccessTokenHandle token, Func<Task<T>> action);
    }

    private sealed class WindowsImpersonationExecutor : IImpersonationExecutor
    {
        public Task<T> RunAsync<T>(SafeAccessTokenHandle token, Func<Task<T>> action) =>
            WindowsIdentity.RunImpersonatedAsync(token, action);
    }

    private static Func<WindowsIdentity?>? _impersonationIdentityResolver;

    /// <summary>
    /// Устанавливает общий resolver Windows identity для приложения. Вызывается при создании каждого DbManager,
    /// поэтому identity не кешируется между пользователями. Передайте <c>null</c>, чтобы отключить impersonation.
    /// </summary>
    /// <param name="resolver">Функция получения Windows identity текущего пользователя.</param>
    public static void ConfigureWindowsImpersonation(Func<WindowsIdentity?>? resolver) =>
        _impersonationIdentityResolver = resolver;

    /// <summary>
    /// Сериализует доступ к единственному соединению скоупа. В Blazor Server скоуп живёт
    /// столько же, сколько circuit, а рендерер может вызвать OnAfterRenderAsync посреди
    /// уже запущенного обработчика — два await'а на одном соединении без MARS дают
    /// InvalidOperationException.
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Создаёт экземпляр <see cref="DbManager"/> с указанной строкой подключения.
    /// Default production factory: <c>() => new SqlConnection(connectionString)</c>.
    /// </summary>
    /// <param name="connectionString">Строка подключения к SQL Server.</param>
    /// <param name="errorHandler">Обработчик ошибок SQL (опционально).</param>
    /// <param name="impersonationIdentity">Пользователь Windows, от имени которого выполняются SQL-операции (опционально).</param>
    /// <param name="impersonationIdentityResolver">Асинхронный источник identity текущего HTTP-запроса или Blazor circuit.</param>
    /// <param name="resourceDataSource">Data Source строки DS_resource для распределённых запросов.</param>
    /// <param name="documentDataSource">Data Source строки DS_doc для распределённых запросов.</param>
    public DbManager(string connectionString, ISqlErrorHandler? errorHandler = null,
        WindowsIdentity? impersonationIdentity = null,
        Func<Task<WindowsIdentity?>>? impersonationIdentityResolver = null,
        string? resourceDataSource = null, string? documentDataSource = null)
        : this(connectionString, errorHandler, () => new SqlConnection(connectionString), impersonationIdentity,
            impersonationIdentityResolver, resourceDataSource: resourceDataSource, documentDataSource: documentDataSource)
    {
    }

    /// <summary>
    /// Создаёт экземпляр с injectable connection factory (CTFR3.3 test seam).
    /// </summary>
    internal DbManager(string connectionString, ISqlErrorHandler? errorHandler,
        Func<DbConnection> connectionFactory, WindowsIdentity? impersonationIdentity = null,
        Func<Task<WindowsIdentity?>>? impersonationIdentityResolver = null,
        IImpersonationExecutor? impersonationExecutor = null,
        string? resourceDataSource = null, string? documentDataSource = null)
    {
        _connectionString = connectionString ?? throw new ArgumentNullException(nameof(connectionString));
        _errorHandler = errorHandler;
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
        ImpersonationIdentity = impersonationIdentity ?? _impersonationIdentityResolver?.Invoke();
        _asyncImpersonationIdentityResolver = impersonationIdentityResolver;
        _impersonationExecutor = impersonationExecutor ?? new WindowsImpersonationExecutor();
        _resourceDataSource = resourceDataSource;
        _documentDataSource = documentDataSource;
    }

    /// <summary>Пользователь Windows, от имени которого выполняются SQL-операции, или <c>null</c> для идентичности процесса.</summary>
    public WindowsIdentity? ImpersonationIdentity { get; }

    /// <summary>
    /// Строка подключения к SQL Server.
    /// </summary>
    public string ConnectionString => _connectionString;

    /// <summary>Подставляет настроенные связанные серверы в шаблоны {0}.Справочники и {1}.Документы.</summary>
    /// <param name="sql">SQL-шаблон из SQLQueries.</param>
    /// <returns>SQL с четырёхкомпонентными именами либо локальными именами, если отдельный сервер не задан.</returns>
    public string FormatDistributedQuery(string sql)
    {
        ArgumentException.ThrowIfNullOrEmpty(sql);
        return sql
            .Replace("{0}.", LinkedServerPrefix(_resourceDataSource), StringComparison.Ordinal)
            .Replace("{1}.", LinkedServerPrefix(_documentDataSource), StringComparison.Ordinal);
    }

    private static string LinkedServerPrefix(string? dataSource)
    {
        if (string.IsNullOrWhiteSpace(dataSource))
            return string.Empty;
        var name = dataSource.Trim();
        if (name.Length > 1 && name[0] == '[' && name[^1] == ']')
            name = name[1..^1];
        return $"[{name.Replace("]", "]]")}].";
    }

    /// <summary>
    /// Создаёт независимое подключение с тем же Windows identity и асинхронным resolver.
    /// Предназначено для параллельных операций, которым нельзя использовать общее соединение скоупа.
    /// </summary>
    /// <param name="connectionString">Другая строка подключения или <c>null</c> для текущей.</param>
    /// <param name="errorHandler">Отдельный обработчик ошибок или <c>null</c> без обработчика.</param>
    public DbManager CreateIndependent(string? connectionString = null, ISqlErrorHandler? errorHandler = null) =>
        new(connectionString ?? _connectionString, errorHandler, ImpersonationIdentity, _asyncImpersonationIdentityResolver,
            _resourceDataSource, _documentDataSource);

    /// <summary>
    /// Ленивое подключение к SQL Server. Открывается при первом обращении, повторно используется в рамках скоупа.
    /// ВНИМАНИЕ: выполнять запросы напрямую через это свойство НЕЛЬЗЯ — только через методы
    /// <see cref="DbManager"/> или <see cref="RunAsync{T}"/>.
    /// </summary>
    public SqlConnection Connection => (SqlConnection)GetDbConnection();

    /// <summary>
    /// Выполняет операцию на соединении скоупа под шлюзом. Единственный законный способ
    /// работать с <see cref="SqlConnection"/> снаружи DbManager.
    /// Внутри действия нельзя вызывать другие методы DbManager — шлюз не реентерабельный.
    /// Результат обязан быть буферизованным (Dapper по умолчанию buffered: true):
    /// незакрытый reader после выхода из-под шлюза вернёт ошибку.
    /// </summary>
    public Task<T> RunAsync<T>(Func<SqlConnection, Task<T>> action)
        => RunCoreAsync<T>(dbConn => action((SqlConnection)dbConn));

    /// <summary>Выполняет SQL batch под шлюзом и передаёт любую SQL-ошибку с текстом и параметрами в обработчик.</summary>
    public Task<T> RunAsync<T>(string sql, object? parameters, Func<SqlConnection, Task<T>> action)
        => RunCoreAsync<T>(dbConn => action((SqlConnection)dbConn), sql, parameters);

    /// <summary>
    /// Ленивое получение соединения через factory (CTFR3.3/3.4).
    /// </summary>
    private DbConnection GetDbConnection()
    {
        if (_connection is null)
            _connection = _connectionFactory();
        if (_connection.State != ConnectionState.Open)
            _connection.Open();
        return _connection;
    }

    /// <summary>
    /// Test seam: RunAsync для произвольного <see cref="DbConnection"/> (CTFR3.4).
    /// </summary>
    internal Task<T> RunDbAsync<T>(Func<DbConnection, Task<T>> action)
        => RunCoreAsync<T>(action);

    internal Task<T> RunDbAsync<T>(string sql, object? parameters, Func<DbConnection, Task<T>> action)
        => RunCoreAsync(action, sql, parameters);

    /// <summary>
    /// Единый execution core: gate + error routing (CTFR3.5).
    /// Обработчик вызывается ПОСЛЕ освобождения _gate; SQL batch передаёт контекст для любой SQL-ошибки.
    /// </summary>
    private async Task<T> RunCoreAsync<T>(
        Func<DbConnection, Task<T>> action,
        string? commandText = null,
        object? parameters = null)
    {
        try
        {
            return await RunUnderGateAsync(action);
        }
        catch (Exception failure)
        {
            // Gate is already released. A failing enlisted statement takes precedence over
            // the enclosing batch's label and parameters, even for a domain rejection wrapper.
            if (DbEnlistedDiagnostics.Take(failure) is { } captured)
                _errorHandler?.HandleSqlError(captured.Error, _connectionString, captured.Command.Text,
                    ExtractParams(captured.Command.Parameters));
            else if (failure is SqlException sql && (IsConnectivityError(sql) || commandText is not null))
                _errorHandler?.HandleSqlError(sql, _connectionString, commandText ?? "RunAsync", ExtractParams(parameters));
            throw;
        }
    }

    /// <summary>
    /// Выполняет action под _gate. Gate released в finally до возврата (CTFR3.5).
    /// При наличии Windows identity соединение и операция выполняются через RunImpersonatedAsync.
    /// Асинхронный resolver вызывается перед операцией, когда AuthenticationStateProvider circuit уже доступен.
    /// </summary>
    private async Task<T> RunUnderGateAsync<T>(Func<DbConnection, Task<T>> action)
    {
        await _gate.WaitAsync();
        try
        {
            var identity = ImpersonationIdentity;
            if (identity is null && _asyncImpersonationIdentityResolver is not null)
                identity = await _asyncImpersonationIdentityResolver();
            if (identity is not null)
                return await _impersonationExecutor.RunAsync(identity.AccessToken, () => action(GetDbConnection()));
            return await action(GetDbConnection());
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Выполняет хранимую процедуру и возвращает коллекцию сущностей.
    /// </summary>
    public async Task<IEnumerable<T>> QueryStoredProcAsync<T>(string storedProcName, object? parameters = null, int? commandTimeout = null)
    {
        try
        {
            return await RunCoreAsync(c => c.QueryAsync<T>(storedProcName, parameters, commandType: CommandType.StoredProcedure, commandTimeout: commandTimeout),
                storedProcName, parameters);
        }
        catch (SqlException ex) when (IsConnectivityError(ex))
        {
            return [];
        }
    }

    /// <summary>
    /// Выполняет raw SQL-запрос на выборку и возвращает коллекцию сущностей.
    /// </summary>
    public async Task<IEnumerable<T>> QueryAsync<T>(string sql, object? parameters = null, int? commandTimeout = null)
    {
        try
        {
            return await RunCoreAsync(c => c.QueryAsync<T>(sql, parameters, commandTimeout: commandTimeout),
                sql, parameters);
        }
        catch (SqlException ex) when (IsConnectivityError(ex))
        {
            return [];
        }
    }

    /// <summary>
    /// Выполняет обязательный для операции raw SQL-запрос с отменой и не подменяет потерю соединения пустым результатом.
    /// </summary>
    public Task<IEnumerable<T>> QueryRequiredAsync<T>(
        string sql,
        object? parameters = null,
        CancellationToken cancellationToken = default) =>
        QueryRequiredCoreAsync<T>(sql, parameters, CommandType.Text, cancellationToken);

    /// <summary>Читает данные процедурой, не подменяя сетевой отказ пустым набором.</summary>
    public Task<IEnumerable<T>> QueryRequiredStoredProcAsync<T>(
        string procedure,
        object? parameters = null,
        CancellationToken cancellationToken = default) =>
        QueryRequiredCoreAsync<T>(procedure, parameters, CommandType.StoredProcedure, cancellationToken);

    private Task<IEnumerable<T>> QueryRequiredCoreAsync<T>(
        string sql, object? parameters, CommandType commandType, CancellationToken cancellationToken) =>
        RunCoreAsync(c => c.QueryAsync<T>(
            new CommandDefinition(sql, parameters, commandType: commandType, cancellationToken: cancellationToken)),
            sql, parameters);

    /// <summary>
    /// Выполняет хранимую процедуру и возвращает скалярное значение.
    /// </summary>
    public async Task<T?> ExecuteScalarAsync<T>(string storedProcName, object? parameters = null, CommandType commandType = CommandType.StoredProcedure)
    {
        try
        {
            return await RunCoreAsync(c => c.ExecuteScalarAsync<T>(storedProcName, parameters, commandType: commandType),
                storedProcName, parameters);
        }
        catch (SqlException ex) when (IsConnectivityError(ex))
        {
            return default;
        }
    }

    /// <summary>
    /// Выполняет INSERT или другую пишущую команду со скалярным результатом.
    /// В отличие от read-метода <see cref="ExecuteScalarAsync{T}"/>, любые SQL-ошибки,
    /// включая потерю соединения, выбрасываются вызывающему коду.
    /// </summary>
    public Task<T?> ExecuteWriteScalarAsync<T>(string sql, object? parameters = null) =>
        RunCoreAsync(c => c.ExecuteScalarAsync<T>(sql, parameters, commandType: CommandType.Text),
            sql, parameters);

    /// <summary>
    /// Выполняет команду (INSERT, UPDATE, DELETE) или хранимую процедуру.
    /// </summary>
    public Task<int> ExecuteAsync(
        string storedProcName,
        object? parameters = null,
        CommandType commandType = CommandType.StoredProcedure,
        int? commandTimeout = null) =>
        RunCoreAsync(c => c.ExecuteAsync(storedProcName, parameters, commandType: commandType, commandTimeout: commandTimeout),
            storedProcName, parameters);

    /// <summary>
    /// Извлекает список параметров (имя, значение) из объекта параметров Dapper.
    /// </summary>
    private static IReadOnlyList<(string Name, object? Value)> ExtractParams(object? parameters)
    {
        if (parameters is null)
            return [];

        if (parameters is DynamicParameters dp)
        {
            var list = new List<(string, object?)>();
            foreach (var name in dp.ParameterNames)
            {
                var value = dp.Get<object?>(name);
                list.Add((name, DiagnosticValue(value)));
            }
            return list;
        }

        if (parameters is IEnumerable<KeyValuePair<string, object?>> named)
            return named.Select(parameter => (parameter.Key, DiagnosticValue(parameter.Value))).ToList();

        if (parameters is IEnumerable batch and not string and not byte[])
        {
            var result = new List<(string, object?)>();
            var row = 0;
            foreach (var item in batch)
            {
                foreach (var (name, value) in ExtractParams(item))
                    result.Add(($"[{row}].{name}", value));
                row++;
            }
            return result;
        }

        return parameters.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .Select(p => (p.Name, DiagnosticValue(p.GetValue(parameters))))
            .ToList();
    }

    private static object? DiagnosticValue(object? value) => value switch
    {
        DbString text => text.Value,
        DBNull => null,
        IList values when value is not byte[] => values.Cast<object?>()
            .Select(item => item is DbString itemText ? itemText.Value : item is DBNull ? null : item).ToArray(),
        _ => value
    };

    /// <summary>
    /// Коды ошибок SQL Server, связанные с сетевыми проблемами и недоступностью сервера.
    /// </summary>
    private static readonly HashSet<int> ConnectivityErrorCodes = new()
    {
        2, 40, 53, 64, 121, 233, 258, 4060, 11001, 1231, -1, -2,
    };

    /// <summary>
    /// Определяет, является ли код ошибки SQL Server ошибкой недоступности сервера.
    /// </summary>
    /// <param name="errorNumber">Код ошибки (<see cref="SqlException.Number"/>).</param>
    /// <returns><c>true</c>, если код связан с недоступностью сервера.</returns>
    internal static bool IsConnectivityErrorCode(int errorNumber)
    {
        return ConnectivityErrorCodes.Contains(errorNumber);
    }

    /// <summary>
    /// Определяет, является ли исключение SQL Server ошибкой недоступности сервера
    /// (потеря сетевого соединения, сервер не найден, таймаут подключения).
    /// Такие ошибки не должны ронять страницу — вместо этого показывается оверлей
    /// с автоматическим переподключением.
    /// </summary>
    /// <param name="ex">Исключение SQL Server.</param>
    /// <returns><c>true</c>, если ошибка связана с недоступностью сервера.</returns>
    /// <remarks>
    /// Коды ошибок SQL Server, классифицируемые как connectivity-проблемы:
    /// <list type="bullet">
    ///   <item><b>2</b> — Timeout expired (connection timeout).</item>
    ///   <item><b>40</b> — Could not open a connection to SQL Server (Named Pipes).</item>
    ///   <item><b>53</b> — Named Pipes provider: could not open a connection.</item>
    ///   <item><b>121</b> — Semaphore timeout (resource pool exhaustion).</item>
    ///   <item><b>233</b> — Client was unable to establish a connection (pipe closed).</item>
    ///   <item><b>258</b> — Login timeout expired.</item>
    ///   <item><b>4060</b> — Cannot open database requested by login.</item>
    ///   <item><b>11001</b> — Host not found (Winsock).</item>
    ///   <item><b>1231</b> — Network-related or instance-specific error.</item>
    ///   <item><b>-1</b> — Transport-level error.</item>
    ///   <item><b>-2</b> — DBNETLIB Connection timeout / ATTN timeout.</item>
    /// </list>
    /// Также проверяет <see cref="System.ComponentModel.Win32Exception"/> во
    /// <see cref="Exception.InnerException"/> (например, ошибка 2 «Не удаётся найти указанный файл»).
    /// </remarks>
    public static bool IsConnectivityError(SqlException ex)
    {
        if (ConnectivityErrorCodes.Contains(ex.Number))
            return true;

        // Win32Exception внутри SqlException (например «Не удаётся найти указанный файл»)
        // указывает на проблему на уровне транспорта / сокета
        if (ex.InnerException is System.ComponentModel.Win32Exception win32
            && ConnectivityErrorCodes.Contains(win32.NativeErrorCode))
            return true;

        // Fallback: сообщения о разрыве/невозможности восстановления подключения
        // (драйвер Microsoft.Data.SqlClient может вернуть нестандартный код)
        if (ex.Message.Contains("разрыв подключения", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("восстановление невозможно", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    /// <summary>
    /// Закрывает и освобождает подключение.
    /// </summary>
    public void Dispose()
    {
        if (_connection is not null)
        {
            if (_connection.State != ConnectionState.Closed)
                _connection.Close();
            _connection.Dispose();
            _connection = null;
        }
        _gate.Dispose();
    }
}
