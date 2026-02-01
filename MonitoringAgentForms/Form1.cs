using System;
using System.Collections.Generic; 
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MonitoringAgentForms
{
    public partial class Form1 : Form
    {
        // Поле для хранения "ядра" нашего агента
        private AgentCore _agentCore;

        public Form1()
        {
            InitializeComponent();
        }

        private async void Form1_Load(object sender, EventArgs e)
        {
            // 2. Блокируем UI и показываем статус
            UpdateUIState(false);
            adapterComboBox.Enabled = false;
            LogMessageHandler("Загрузка списка сетевых адаптеров...\n", Color.Black);

            // 3. Асинхронно получаем список
            var adapters = await Task.Run(() => PopulateNetworkAdapters());

            // 4. Обновляем UI по завершении
            adapterComboBox.Items.Clear();
            if (adapters != null && adapters.Count > 0)
            {
                adapterComboBox.Items.AddRange(adapters.ToArray());
                adapterComboBox.SelectedIndex = 0;
                startButton.Enabled = true; // Делаем доступной кнопку "Старт"
                serverUrlTextBox.Enabled = true;
                adapterComboBox.Enabled = true;
                LogMessageHandler("Готов к запуску.\n", Color.Black);
            }
            else
            {
                LogMessageHandler("Сетевые адаптеры не найдены!\n", Color.Red);
                MessageBox.Show("Не удалось найти ни одного сетевого адаптера. Убедитесь, что программа запущена от имени администратора.", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Заполняет ComboBox списком сетевых адаптеров.
        /// </summary>
        private List<string> PopulateNetworkAdapters()
        {
            try
            {
                var category = new PerformanceCounterCategory("Сетевой адаптер");
                return category.GetInstanceNames()
                    .Where(name => !name.Contains("Loopback"))
                    .ToList();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Ошибка при получении списка адаптеров: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Обработчик нажатия на кнопку "Начать мониторинг".
        /// </summary>
        private void startButton_Click(object sender, EventArgs e)
        {
            if (adapterComboBox.SelectedItem == null)
            {
                MessageBox.Show("Пожалуйста, выберите сетевой адаптер.", "Внимание", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (string.IsNullOrWhiteSpace(serverUrlTextBox.Text))
            {
                MessageBox.Show("Пожалуйста, укажите URL сервера.", "Внимание", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string selectedAdapter = adapterComboBox.SelectedItem.ToString();
            string serverUrl = serverUrlTextBox.Text;

            try
            {
                // Создаем и запускаем ядро агента
                _agentCore = new AgentCore(serverUrl, selectedAdapter);
                // Подписываемся на его событие логирования
                _agentCore.OnLogMessage += LogMessageHandler;
                _agentCore.Start();

                UpdateUIState(true);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Критическая ошибка при запуске агента:\n\n{ex.Message}", "Ошибка запуска", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Обработчик нажатия на кнопку "Остановить".
        /// </summary>
        private void stopButton_Click(object sender, EventArgs e)
        {
            _agentCore?.Stop();
            _agentCore?.Dispose();
            _agentCore = null;
            UpdateUIState(false);
        }

        /// <summary>
        /// Метод, который получает сообщения от AgentCore и выводит их в RichTextBox.
        /// </summary>
        private void LogMessageHandler(string message, Color color)
        {
            // Используем Invoke, чтобы безопасно обновить UI из другого потока
            if (logTextBox.InvokeRequired)
            {
                logTextBox.Invoke(new Action(() => LogMessageHandler(message, color)));
            }
            else
            {
                logTextBox.SelectionStart = logTextBox.TextLength;
                logTextBox.SelectionLength = 0;
                logTextBox.SelectionColor = color;
                logTextBox.AppendText(message);
                logTextBox.SelectionColor = logTextBox.ForeColor;
                logTextBox.ScrollToCaret();
            }
        }

        /// <summary>
        /// Управляет доступностью элементов UI.
        /// </summary>
        private void UpdateUIState(bool isAgentRunning)
        {
            startButton.Enabled = !isAgentRunning;
            serverUrlTextBox.Enabled = !isAgentRunning;
            adapterComboBox.Enabled = !isAgentRunning;
            stopButton.Enabled = isAgentRunning;
        }

        /// <summary>
        /// Гарантированно останавливаем агента при закрытии формы.
        /// </summary>
        private void Form1_FormClosing(object sender, FormClosingEventArgs e)
        {
            _agentCore?.Stop();
            _agentCore?.Dispose();
        }
    }
}

