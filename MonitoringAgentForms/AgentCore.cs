using Microsoft.VisualBasic.Devices;
using Newtonsoft.Json;
using System;
using System.CodeDom.Compiler;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

// Логическое объединение классов в одно пространство имен для нашего проекта.
namespace MonitoringAgentForms
{
    /// <summary>
    /// Основной класс-"движок" агента. Инкапсулирует всю логику сбора и отправки данных.
    /// Реализует IDisposable для корректного освобождения системных ресурсов (счетчиков, HTTP-клиента).
    /// </summary>
    public class AgentCore : IDisposable
    {
        // --- Поля класса ---

        // --- Поля для счетчиков производительности ---
        // 'readonly' означает, что значение присваивается только в конструкторе.

        // Счетчик для отслеживания общей загруженности центрального процессора.
        private readonly PerformanceCounter _cpuCounter;
        // Счетчик для отслеживания доступной оперативной памяти.
        private readonly PerformanceCounter _memoryCounter;
        // Счетчик для отслеживания скорости отправки данных по сети (байт/сек).
        private readonly PerformanceCounter _bytesSentCounter;
        // Счетчик для отслеживания скорости получения данных по сети (байт/сек).
        private readonly PerformanceCounter _bytesReceivedCounter;
        // Утилита из Microsoft.VisualBasic для получения информации о компьютере, в данном случае - общего объема ОЗУ.
        private readonly ComputerInfo _computerInfo = new ComputerInfo();
        // HTTP-клиент для отправки данных на сервер. Рекомендуется создавать один экземпляр и переиспользовать его.
        private readonly HttpClient _httpClient = new HttpClient();

        // --- Поля для управления и конфигурации ---

        // URL-адрес центрального сервера, куда будут отправляться отчеты.
        private readonly string _serverUrl;
        // Уникальный идентификатор этого агента (в нашем случае - имя компьютера).
        private readonly string _agentId;
        // Интервал в миллисекундах, с которым агент будет собирать и отправлять данные.
        private readonly int _reportIntervalMs = 1000;
        // Источник токенов отмены. Используется для корректной остановки фоновой задачи.
        private CancellationTokenSource _cancellationTokenSource;

        // --- Событие для связи с UI ---

        /// <summary>
        /// Событие, которое генерируется при появлении нового сообщения для лога.
        /// UI (форма) подпишется на это событие, чтобы отображать сообщения, не нарушая инкапсуляцию.
        /// Action<string, System.Drawing.Color> - делегат, описывающий метод, который принимает строку и цвет.
        /// </summary>
        public event Action<string, System.Drawing.Color> OnLogMessage;

        /// <summary>
        /// Класс-контейнер (DTO - Data Transfer Object) для данных, отправляемых на сервер.
        /// Его структура должна точно соответствовать той, что ожидает сервер.
        /// </summary>
        public class MonitoringReport
        {
            public string AgentId { get; set; }         // ID агента.
            public DateTime Timestamp { get; set; }     // Время сбора данных (в UTC).
            public double CpuLoad { get; set; }         // Загрузка ЦП, %.
            public double MemoryUsage { get; set; }     // Использование памяти, ГБ.
            public long Ping { get; set; }              // Пинг до 8.8.8.8, мс.
            public double NetworkTraffic { get; set; }  // Суммарный трафик, Мбит/с.
        }

        /// <summary>
        /// Конструктор класса. Инициализирует все необходимые ресурсы.
        /// </summary>
        /// <param name="serverUrl">URL-адрес центрального сервера.</param>
        /// <param name="networkInstanceName">Точное имя сетевого адаптера для мониторинга трафика.</param>
        public AgentCore(string serverUrl, string networkInstanceName)
        {
            // Оборачиваем создание ресурсов в try-catch для надежной диагностики.
            try
            {
                // Сохраняем переданные параметры в поля класса.
                _serverUrl = serverUrl;
                // В качестве ID агента используем сетевое имя машины.
                _agentId = Environment.MachineName;

                // Создаем экземпляры счетчиков производительности.
                // Если имена категорий, счетчиков или экземпляра неверны, здесь будет выброшено исключение.
                // Имена зависят от языка операционной системы.
                _cpuCounter = new PerformanceCounter("Процессор", "% загруженности процессора", "_Total");
                _memoryCounter = new PerformanceCounter("Память", "Доступно МБ");
                _bytesSentCounter = new PerformanceCounter("Сетевой адаптер", "Отправлено байт/с", networkInstanceName);
                _bytesReceivedCounter = new PerformanceCounter("Сетевой адаптер", "Получено байт/с", networkInstanceName);

                // "Прогреваем" счетчики. Первый вызов NextValue() у некоторых типов счетчиков всегда возвращает 0.
                // Этот вызов гарантирует, что следующий замер вернет реальное значение.
                _cpuCounter.NextValue();
                _bytesSentCounter.NextValue();
                _bytesReceivedCounter.NextValue();
            }
            catch (Exception ex)
            {
                // Если создать счетчики не удалось, "пробрасываем" исключение наверх.
                // UI (форма) поймает это исключение и покажет пользователю осмысленное сообщение об ошибке.
                throw new InvalidOperationException($"Ошибка при инициализации счетчиков для адаптера '{networkInstanceName}'. Убедитесь, что программа запущена от имени администратора. Ошибка: {ex.Message}", ex);
            }
        }

        /// <summary>
        /// Запускает основной цикл сбора и отправки данных в фоновом потоке.
        /// </summary>
        public void Start()
        {
            // Проверка, чтобы не запустить цикл повторно, если он уже работает.
            if (_cancellationTokenSource != null) return;

            // Создаем новый источник токенов отмены для этого сеанса работы.
            _cancellationTokenSource = new CancellationTokenSource();
            // Запускаем метод ReportingLoop в фоновом потоке из пула потоков.
            // Это предотвращает "замораживание" пользовательского интерфейса.
            Task.Run(() => ReportingLoop(_cancellationTokenSource.Token));
        }

        /// <summary>
        /// Посылает сигнал отмены фоновой задаче, чтобы она корректно завершилась.
        /// </summary>
        public void Stop()
        {
            // Посылаем сигнал отмены. Цикл в ReportingLoop увидит это и выйдет.
            _cancellationTokenSource?.Cancel();
            // Сбрасываем источник, чтобы можно было запустить агент снова.
            _cancellationTokenSource = null;
        }

        /// <summary>
        /// Основной цикл, который работает в фоновом потоке.
        /// </summary>
        /// <param name="token">Токен отмены, который позволяет остановить цикл извне.</param>
        private async Task ReportingLoop(CancellationToken token)
        {
            // Логируем начало работы.
            Log($"Агент '{_agentId}' запущен. \nОтправка данных на: {_serverUrl}", System.Drawing.Color.Black);

            // Цикл работает, пока не будет получен сигнал отмены.
            while (!token.IsCancellationRequested)
            {
                // Оборачиваем итерацию в try-catch, чтобы ошибка в одном цикле не остановила всего агента.
                try
                {
                    // Создаем новый отчет.
                    var report = new MonitoringReport
                    {
                        AgentId = _agentId,
                        Timestamp = DateTime.UtcNow,
                        CpuLoad = GetCurrentCpuLoad(),
                        MemoryUsage = GetUsedMemoryGb(),
                        Ping = await GetCurrentPingAsync(),
                        NetworkTraffic = GetCurrentNetworkTrafficMbps()
                    };

                    // Асинхронно отправляем отчет на сервер.
                    await SendDataToServer(report);
                }
                catch (Exception ex)
                {
                    // Если произошла ошибка (например, сервер недоступен), логируем ее.
                    Log($"Не удалось отправить данные: {ex.Message}", System.Drawing.Color.DarkOrange);
                }

                // Ожидаем заданный интервал перед следующей итерацией.
                try
                {
                    // Task.Delay учитывает токен отмены, поэтому при вызове Stop() ожидание немедленно прервется.
                    await Task.Delay(_reportIntervalMs, token);
                }
                catch (TaskCanceledException)
                {
                    // Это исключение возникает, когда Task.Delay прерывается токеном. Это штатный выход из цикла.
                    break;
                }
            }
            // Логируем остановку работы.
            Log($"Агент остановлен.", System.Drawing.Color.Black);
        }

        /// <summary>
        /// Сериализует отчет в JSON и отправляет его на сервер через HTTP POST.
        /// </summary>
        private async Task SendDataToServer(MonitoringReport report)
        {
            // Собираем полный URL, безопасно удаляя возможный слэш в конце.
            string url = $"{_serverUrl.TrimEnd('/')}/api/report";
            // Превращаем C#-объект в строку формата JSON.
            string jsonPayload = JsonConvert.SerializeObject(report);
            // Упаковываем JSON-строку в тело HTTP-запроса, указывая кодировку и тип контента.
            var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

            // Асинхронно отправляем POST-запрос.
            var response = await _httpClient.PostAsync(url, content);

            // Проверяем, ответил ли сервер кодом успеха (2xx, например, 200 OK).
            if (response.IsSuccessStatusCode)
            {
                // Если да, логируем успешное сообщение с данными.
                Log($"CPU: {report.CpuLoad:F1}%, Mem: {report.MemoryUsage:F1} GB, Ping: {report.Ping} ms, Traffic: {report.NetworkTraffic:F2} Mbps", System.Drawing.Color.Green);
            }
            else
            {
                // Если нет, логируем код ошибки.
                Log($"Сервер ответил с ошибкой: {response.StatusCode}", System.Drawing.Color.Red);
            }
        }

        /// <summary>
        /// Вспомогательный метод для генерации события лога.
        /// </summary>
        private void Log(string message, System.Drawing.Color color)
        {
            // Безопасно вызывает событие OnLogMessage, только если на него есть подписчики (т.е. не равно null).
            // '?' - это null-conditional оператор.
            OnLogMessage?.Invoke($"[{DateTime.Now:T}] {message}\n", color);
        }

        // --- Методы сбора данных ---

        /// <summary>
        /// Возвращает текущую общую загрузку ЦП в процентах.
        /// </summary>
        private float GetCurrentCpuLoad() => _cpuCounter.NextValue();

        /// <summary>
        /// Вычисляет и возвращает объем ИСПОЛЬЗОВАННОЙ физической памяти в ГБ.
        /// </summary>
        private double GetUsedMemoryGb()
        {
            double totalMemory = _computerInfo.TotalPhysicalMemory; // Объем ОЗУ в байтах
            double availableMemoryMb = _memoryCounter.NextValue(); // Доступно ОЗУ в МБ
            double usedMemory = totalMemory - (availableMemoryMb * 1024 * 1024); // Вычисляем использованную память в байтах
            return usedMemory / (1024 * 1024 * 1024); // Конвертируем в ГБ
        }

        /// <summary>
        /// Асинхронно пингует хост 8.8.8.8 и возвращает время отклика.
        /// </summary>
        private async Task<long> GetCurrentPingAsync()
        {
            // 'using' гарантирует, что ресурсы объекта Ping будут освобождены.
            using (var pinger = new Ping())
            {
                try
                {
                    // Отправляем пинг с таймаутом в 1 секунду.
                    PingReply reply = await pinger.SendPingAsync("8.8.8.8", 1000);
                    // Если статус "Успех", возвращаем время, иначе -1 как индикатор ошибки.
                    return reply.Status == IPStatus.Success ? reply.RoundtripTime : -1;
                }
                catch
                {
                    // Если произошла ошибка сети, также возвращаем -1.
                    return -1;
                }
            }
        }

        /// <summary>
        /// Возвращает текущий суммарный сетевой трафик в Мегабитах в секунду.
        /// </summary>
        private double GetCurrentNetworkTrafficMbps()
        {
            float bytesSent = _bytesSentCounter.NextValue();
            float bytesReceived = _bytesReceivedCounter.NextValue();
            // (Байты * 8 = Биты; Биты / 1024 / 1024 = Мегабиты)
            return ((bytesSent + bytesReceived) * 8) / (1024 * 1024);
        }

        /// <summary>
        /// Освобождает все управляемые и неуправляемые ресурсы.
        /// </summary>
        public void Dispose()
        {
            // Останавливаем фоновый цикл.
            Stop();
            // Вызываем Dispose у всех объектов, которые это поддерживают, чтобы освободить системные ресурсы.
            _cpuCounter?.Dispose();
            _memoryCounter?.Dispose();
            _bytesSentCounter?.Dispose();
            _bytesReceivedCounter?.Dispose();
            _httpClient?.Dispose();
            _cancellationTokenSource?.Dispose();
        }
    }
}
