using System.Collections.Concurrent;
using BotCripto.Models;
using BotCripto.Strategies;

namespace BotCripto.Services;

public class BotSchedulerService
{
    private const int CandlesPerAnalysis = 300;  // stessa finestra del backtest
    private const int MaxConcurrentFetches = 4;
    private const int MinCandlesForAnalysis = Sma200Strategy.MinCandles; // minimo richiesto dalla strategia
    // Un segnale viene valutato solo entro questo tempo dalla chiusura della candela (niente ingressi in ritardo)
    private static readonly TimeSpan SignalFreshness = TimeSpan.FromMinutes(30);

    private readonly CryptoDataService _dataService;
    private readonly NotificationService _notificationService;
    private readonly ReportingService _reportingService;
    private readonly Sma200Strategy _smaStrategy;
    private readonly RiskManager _riskManager;
    private Timer? _marketCheckTimer;
    private Timer? _weeklyReportTimer;
    private bool _isRunning = false;
    private int _cycleRunning = 0;
    private DateTime? _lastScannedCandle;
    // Il controllo gira spesso rispetto alla chiusura delle candele: la finestra di freschezza (30 min) contiene più tick,
    // così un tick in ritardo/saltato non fa perdere il segnale. La scansione dei simboli avviene una sola volta per candela.
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(10);

    private readonly string _timeframe;
    private readonly TimeSpan _timeframeSpan;
    private decimal _realizedPnl;
    private int _checksPerformed = 0;
    private int _signalsGenerated = 0;
    private int _tradesRecorded = 0;
    private readonly Dictionary<string, int> _cumulativeRejectionCounts = new();

    // Capitale investibile illimitato: nessun importo totale, solo un importo fisso per trade (capitalPerTrade)
    public BotSchedulerService(string timeframe, decimal rewardRiskRatio, decimal capitalPerTrade)
    {
        _timeframe = timeframe;
        _timeframeSpan = BacktestService.TimeframeToTimeSpan(timeframe);
        _dataService = new CryptoDataService();
        _notificationService = new NotificationService();
        _reportingService = new ReportingService();
        _smaStrategy = new Sma200Strategy();
        _riskManager = new RiskManager(
            positionValue: capitalPerTrade,   // importo fisso per trade (€)
            rewardRiskRatio: rewardRiskRatio, // take profit = R:R × distanza dello stop
            buyCommissionPercent: 1.0m,   // 1% commissione di acquisto
            sellCommissionPercent: 1.0m,  // 1% commissione di vendita
            taxRate: 0.26m                    // 26% tasse
        );
    }

    public async Task StartAsync()
    {
        if (_isRunning)
        {
            Console.WriteLine("Bot è già in esecuzione.");
            return;
        }

        _isRunning = true;
        Console.WriteLine("\n🤖 Bot 10 avviato! (paper trading: nessun ordine reale)");
        Console.WriteLine($"📊 Monitoraggio ogni {CheckInterval.TotalMinutes:F0} minuti, candele {_timeframe}...\n");

        // Esegui il primo controllo immediatamente
        await CheckMarketAsync();

        // Timer di controllo periodico (stop/target dei trade aperti + ricerca segnali a candela chiusa)
        _marketCheckTimer = new Timer(
            async _ => await CheckMarketAsync(),
            null,
            CheckInterval,
            CheckInterval);

        // Timer per il report settimanale (ogni lunedì alle 00:00)
        var now = DateTime.UtcNow;
        var daysToMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        var nextMonday = now.Date.AddDays(daysToMonday); // lunedì alle 00:00 UTC
        if (nextMonday <= now)
            nextMonday = nextMonday.AddDays(7);

        var timeUntilMonday = nextMonday - now;
        _weeklyReportTimer = new Timer(
            _ =>
            {
                try { _reportingService.GenerateWeeklyReport(); }
                catch (Exception ex) { Console.WriteLine($"❌ Errore nel report settimanale: {ex.Message}"); }
            },
            null,
            timeUntilMonday,
            TimeSpan.FromDays(7));

        Console.WriteLine($"⏰ Prossimo report settimanale: {nextMonday:yyyy-MM-dd HH:mm:ss} UTC");

        await Task.Delay(-1);
    }

    public void Stop()
    {
        if (!_isRunning)
            return;

        _isRunning = false;
        _marketCheckTimer?.Dispose();
        _weeklyReportTimer?.Dispose();
        Console.WriteLine("\n🛑 Bot 10 fermato.");
    }

    private async Task CheckMarketAsync()
    {
        // Il timer scatta ogni 10 minuti anche se il ciclo precedente non è finito: mai due cicli insieme,
        // altrimenti lo stesso segnale verrebbe registrato due volte.
        if (Interlocked.Exchange(ref _cycleRunning, 1) == 1)
        {
            Console.WriteLine("⏭️  Ciclo precedente ancora in corso: questo ciclo viene saltato.");
            return;
        }

        CycleRecord? cycle = null;
        try
        {
            _checksPerformed++;
            var now = DateTime.UtcNow;
            cycle = new CycleRecord { CycleNumber = _checksPerformed, StartTime = now, Timeframe = _timeframe };
            Console.WriteLine($"\n⏱️  Ciclo #{_checksPerformed} - {now:yyyy-MM-dd HH:mm:ss} UTC");

            // Cache per ciclo; il download è limitato a poche richieste concorrenti
            var candleCache = new ConcurrentDictionary<string, Task<List<Candle>>>();
            using var fetchGate = new SemaphoreSlim(MaxConcurrentFetches);
            async Task<List<Candle>> FetchCandlesAsync(string symbol)
            {
                await fetchGate.WaitAsync();
                try
                {
                    return (await _dataService.GetCandlesAsync(symbol, _timeframe, CandlesPerAnalysis)).OrderBy(c => c.Time).ToList();
                }
                finally
                {
                    fetchGate.Release();
                }
            }
            Task<List<Candle>> GetCandlesCachedAsync(string symbol) => candleCache.GetOrAdd(symbol, FetchCandlesAsync);

            // 1) Paper trading: chiudi i trade aperti che hanno toccato stop loss o target
            int tradesClosed = await CloseTradesAtStopOrTargetAsync(GetCandlesCachedAsync);

            // Trade gestiti dal paper trading (quelli registrati prima non hanno stop/target e vengono ignorati)
            var managedTrades = _reportingService.GetAllTrades().Where(t => t.IsPaperManaged).ToList();
            var openTrades = managedTrades.Where(t => t.Status == "Open").ToList();
            _realizedPnl = managedTrades.Where(t => t.Status == "Closed").Sum(t => t.Profit ?? 0);

            int signalsFound = 0;
            int signalsFiltered = 0;
            var rejectionCounts = new Dictionary<string, int>();

            void CountRejection(string category)
            {
                rejectionCounts.TryGetValue(category, out var c);
                rejectionCounts[category] = c + 1;

                _cumulativeRejectionCounts.TryGetValue(category, out var cc);
                _cumulativeRejectionCounts[category] = cc + 1;
            }

            // 2) I segnali si valutano solo su candele chiuse (come nel backtest) e solo subito dopo la chiusura
            // L'ultima candela chiusa si ricava dal calendario (candele allineate all'epoca UTC)
            var lastCloseEnd = (DateTime?)new DateTime(now.Ticks / _timeframeSpan.Ticks * _timeframeSpan.Ticks, DateTimeKind.Utc);
            var lastClosedTime = lastCloseEnd - _timeframeSpan;
            bool newCandle = lastCloseEnd != null && now - lastCloseEnd.Value <= SignalFreshness && _lastScannedCandle != lastClosedTime;

            cycle.NewCandle = newCandle;
            cycle.SignalCandleTime = lastClosedTime;

            if (!newCandle)
            {
                var nextClose = lastCloseEnd?.Add(_timeframeSpan);
                Console.WriteLine($"🕒 Nessuna candela {_timeframe} appena chiusa: ricerca segnali alla prossima chiusura ({nextClose:yyyy-MM-dd HH:mm} UTC).");
            }
            else
            {
                Console.WriteLine($"🕯️  Candela {_timeframe} chiusa alle {lastCloseEnd:yyyy-MM-dd HH:mm} UTC: ricerca segnali");

                // Regime di mercato BTC (sopra/sotto la EMA50) sulla candela appena chiusa: solo informativo,
                // il filtro sui long è disattivato nella strategia (BtcRegimeFilterOnLong)
                var btcBullish = Sma200Strategy.IsBtcBullish(ClosedCandles(await GetCandlesCachedAsync("BTC"), now));
                Console.WriteLine($"₿ Regime BTC: {(btcBullish == null ? "sconosciuto" : btcBullish.Value ? "rialzista" : "ribassista")} (non filtra i long)");

                _lastScannedCandle = lastClosedTime;
                var cryptos = await _dataService.GetLargeCapCryptocurrenciesAsync();
                cycle.CryptosAnalyzed = cryptos.Count;
                Console.WriteLine($"📈 Analizzando {cryptos.Count} criptovalute (max 500 per performance)...");

                var allTrades = _reportingService.GetAllTrades();
                var openSymbols = openTrades.Select(t => t.Symbol).ToHashSet();
                var registeredSignals = allTrades.Where(t => t.SignalCandleTime == lastClosedTime).Select(t => t.Symbol).ToHashSet();

                // Scarica in parallelo (con limite) solo i simboli che verranno analizzati; gli errori emergono nel loop per simbolo
                // (anche quelli con posizione aperta: servono per la classifica di liquidità)
                var toFetch = cryptos.Select(c => GetCandlesCachedAsync(c.Symbol)).ToList();
                try { await Task.WhenAll(toFetch); } catch { /* gestito per simbolo più sotto */ }
                var candidates = new List<(Cryptocurrency crypto, AnalysisResult analysis, List<Candle> candles)>();

                // Classifica di liquidità: volume medio in USDT delle 20 candele precedenti a quella del segnale;
                // si valutano solo i primi TopLiquidSymbols simboli (come nel backtest)
                var dollarVolumes = new Dictionary<string, decimal>();
                foreach (var c in cryptos)
                {
                    try
                    {
                        var closed = ClosedCandles(await GetCandlesCachedAsync(c.Symbol), now);
                        if (closed.Count > 0 && closed.Last().Time == lastClosedTime)
                            dollarVolumes[c.Symbol] = Sma200Strategy.AvgDollarVolume(closed);
                    }
                    catch { /* il simbolo verrà scartato più sotto */ }
                }
                var liquidityThreshold = Sma200Strategy.TopLiquidityThreshold(dollarVolumes.Values);
                Console.WriteLine($"💧 Filtro liquidità: primi {Sma200Strategy.TopLiquidSymbols} simboli per volume medio 20 candele (soglia ≈ {liquidityThreshold:N0} USDT)");

                foreach (var crypto in cryptos)
                {
                    try
                    {
                        if (openSymbols.Contains(crypto.Symbol))
                        {
                            CountRejection("Posizione già aperta sul simbolo");
                            continue;
                        }

                        if (registeredSignals.Contains(crypto.Symbol))
                        {
                            CountRejection("Segnale di questa candela già registrato");
                            continue;
                        }

                        var candles = ClosedCandles(await GetCandlesCachedAsync(crypto.Symbol), now);

                        if (candles.Count < MinCandlesForAnalysis)
                        {
                            CountRejection($"Dati insufficienti (candele < {MinCandlesForAnalysis})");
                            continue;
                        }

                        if (candles.Last().Time != lastClosedTime)
                        {
                            CountRejection("Ultima candela non aggiornata");
                            continue;
                        }

                        if (!dollarVolumes.TryGetValue(crypto.Symbol, out var dollarVolume) || dollarVolume < liquidityThreshold)
                        {
                            CountRejection("Liquidità: fuori dai primi simboli per volume");
                            continue;
                        }

                        // ✅ STRATEGIA PRINCIPALE: SMA 200
                        var smaResult = _smaStrategy.Analyze(crypto.Symbol, candles, btcBullish);

                        if (smaResult.IsSignal)
                            candidates.Add((crypto, smaResult, candles));
                        else
                            CountRejection(RejectionLabel(smaResult.Rejection));

                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"   ⚠️  {crypto.Symbol}: {ex.Message}");
                    }
                }

                // Dal segnale più forte al più debole (capitale illimitato: entrano tutti i segnali validi)
                foreach (var (crypto, smaResult, candles) in candidates.OrderByDescending(c => c.analysis.Indicators.GetValueOrDefault("SignalStrength")))
                {
                    var isLong = smaResult.Signal.Contains("BUY");

                    // Tetto alle posizioni aperte (come nel backtest): i segnali più forti hanno la precedenza
                    if (openTrades.Count >= Sma200Strategy.MaxOpenPositions)
                    {
                        var capRecord = SignalRecord.FromAnalysis(smaResult, _timeframe, lastClosedTime!.Value, candles.Last().Close, isLong);
                        capRecord.Accepted = false;
                        capRecord.RejectionReason = RejectionLabel(RejectionReason.MaxConcurrentTrades);
                        _reportingService.SaveSignal(capRecord);
                        signalsFiltered++;
                        CountRejection(RejectionLabel(RejectionReason.MaxConcurrentTrades));
                        continue;
                    }

                    // Ingresso alla chiusura della candela del segnale (come nel backtest), non al prezzo live:
                    // lo stop della strategia è calcolato su quella candela e i controlli stop/target partono dalla successiva.
                    var entryPrice = candles.Last().Close;
                    var positionResult = _riskManager.CalculatePosition(
                        crypto.Symbol,
                        entryPrice,
                        CalculateVolatility(candles),
                        isLong,
                        smaResult.Indicators.GetValueOrDefault("StopLoss")
                    );

                    var signalRecord = SignalRecord.FromAnalysis(smaResult, _timeframe, lastClosedTime!.Value, entryPrice, isLong);

                    if (!positionResult.IsValid)
                    {
                        // La scansione avviene una sola volta per candela: il segnale scartato viene salvato una volta sola
                        signalRecord.Accepted = false;
                        signalRecord.RejectionReason = RejectionLabel(positionResult.Rejection);
                        _reportingService.SaveSignal(signalRecord);
                        signalsFiltered++;
                        CountRejection(RejectionLabel(positionResult.Rejection));
                        continue;
                    }

                    smaResult.Indicators["StopLoss"] = positionResult.StopLossPrice;
                    smaResult.Indicators["Target"] = positionResult.TargetPrice;
                    smaResult.Indicators["PositionSize"] = positionResult.PositionSize;
                    smaResult.Indicators["RiskRewardRatio"] = positionResult.RiskRewardRatio;
                    smaResult.Indicators["ExpectedProfit"] = positionResult.ExpectedProfit;

                    await _notificationService.SendNotificationAsync(smaResult);
                    var trade = _reportingService.RecordTrade(
                        crypto.Symbol,
                        entryPrice,
                        "SMA 200",
                        isLong,
                        positionResult.StopLossPrice,
                        positionResult.TargetPrice,
                        positionResult.PositionSize,
                        lastClosedTime!.Value);
                    openTrades.Add(trade);

                    signalRecord.Accepted = true;
                    signalRecord.StopLoss = positionResult.StopLossPrice;
                    signalRecord.Target = positionResult.TargetPrice;
                    signalRecord.PositionSize = positionResult.PositionSize;
                    signalRecord.RiskRewardRatio = positionResult.RiskRewardRatio;
                    signalRecord.ExpectedProfit = positionResult.ExpectedProfit;
                    signalRecord.TradeId = trade.Id;
                    _reportingService.SaveSignal(signalRecord);

                    _signalsGenerated++;
                    _tradesRecorded++;
                    signalsFound++;
                }
            }

            cycle.TradesClosed = tradesClosed;
            cycle.SignalsFound = signalsFound;
            cycle.SignalsFiltered = signalsFiltered;
            cycle.OpenTrades = openTrades.Count;
            cycle.CapitalCommitted = openTrades.Sum(t => t.EntryPrice * t.PositionSize);
            cycle.RealizedPnl = _realizedPnl;
            if (rejectionCounts.Count > 0)
                cycle.RejectionCounts = Newtonsoft.Json.JsonConvert.SerializeObject(rejectionCounts);

            // Report del ciclo
            Console.WriteLine($"\n✅ Ciclo completato:");
            Console.WriteLine($"   • Trade chiusi (stop/target): {tradesClosed}");
            Console.WriteLine($"   • Segnali trovati: {signalsFound}");
            Console.WriteLine($"   • Segnali filtrati (rischio): {signalsFiltered}");
            Console.WriteLine($"   • Trade aperti: {openTrades.Count} (capitale impegnato €{openTrades.Sum(t => t.EntryPrice * t.PositionSize):F2})");
            Console.WriteLine($"   • P&L realizzato: €{_realizedPnl:F2}");

            if (rejectionCounts.Count > 0)
            {
                Console.WriteLine("\n📊 Motivi di scarto in questo ciclo:");
                foreach (var kv in rejectionCounts.OrderByDescending(k => k.Value))
                {
                    Console.WriteLine($"   • {kv.Key}: {kv.Value}");
                }
            }

            // Calcola e mostra metriche giornaliere ogni 10 cicli
            if (_checksPerformed % 10 == 0)
            {
                var metrics = _riskManager.CalculatePerformanceMetrics(managedTrades);
                if (metrics.TotalTrades > 0)
                {
                    Console.WriteLine($"\n📊 Metriche cumulative paper trading (dopo {_checksPerformed} cicli):");
                    Console.WriteLine($"   • Trade chiusi: {metrics.TotalTrades}");
                    Console.WriteLine($"   • Win Rate: {metrics.WinRate:P}");
                    Console.WriteLine($"   • Profit Factor: {metrics.ProfitFactor:F2}");
                    Console.WriteLine($"   • Total P&L (netto commissioni): €{metrics.TotalProfit:F2}");
                    Console.WriteLine($"   • Expectancy: €{metrics.Expectancy:F2}");
                }

                if (_cumulativeRejectionCounts.Count > 0)
                {
                    Console.WriteLine($"\n📊 Motivi di scarto cumulativi (dopo {_checksPerformed} cicli):");
                    foreach (var kv in _cumulativeRejectionCounts.OrderByDescending(k => k.Value))
                    {
                        Console.WriteLine($"   • {kv.Key}: {kv.Value}");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"❌ Errore nel controllo del mercato: {ex.Message}");
            if (cycle != null)
                cycle.Error = ex.Message;
        }
        finally
        {
            // Salva il ciclo nella tabella bot10.bot10_cycles (anche se terminato con errore)
            if (cycle != null)
            {
                cycle.EndTime = DateTime.UtcNow;
                _reportingService.SaveCycle(cycle);
            }
            Interlocked.Exchange(ref _cycleRunning, 0);
        }
    }

    // Candele il cui periodo è già terminato (Time è l'inizio della candela): esclude quella ancora in formazione.
    private List<Candle> ClosedCandles(List<Candle> candles, DateTime now) =>
        candles.Where(c => c.Time + _timeframeSpan <= now).ToList();

    // Paper trading: stessa regola del backtest. Un trade si chiude quando una candela successiva a quella
    // del segnale tocca lo stop loss o il target; se li tocca entrambi si assume lo stop (ipotesi conservativa).
    private async Task<int> CloseTradesAtStopOrTargetAsync(Func<string, Task<List<Candle>>> getCandlesAsync)
    {
        int closed = 0;
        var openTrades = _reportingService.GetAllTrades().Where(t => t.Status == "Open" && t.IsPaperManaged).ToList();

        foreach (var trade in openTrades)
        {
            try
            {
                var candles = (await getCandlesAsync(trade.Symbol)).OrderBy(c => c.Time).ToList();
                // Con il trailing lo stop si rigioca dalla candela del segnale: parte dallo stop iniziale salvato nel trade
                // (mai sovrascritto) e a ogni candela chiusa segue il prezzo; così non serve persistere lo stop aggiornato.
                var stop = trade.StopLoss;
                for (int i = 0; i < candles.Count; i++)
                {
                    var candle = candles[i];
                    if (candle.Time <= trade.SignalCandleTime)
                        continue;
                    // La candela ancora in formazione non muove lo stop, ma può comunque toccarlo
                    bool candleClosed = candle.Time + _timeframeSpan <= DateTime.UtcNow;

                    bool hitStop = trade.IsLong ? candle.Low <= stop : candle.High >= stop;
                    bool hitTarget = trade.TargetPrice > 0 && (trade.IsLong ? candle.High >= trade.TargetPrice : candle.Low <= trade.TargetPrice);
                    if (!hitStop && !hitTarget)
                    {
                        if (Sma200Strategy.UseTrailingStop && candleClosed)
                            stop = Sma200Strategy.TrailStop(stop, trade.IsLong, candles, i);
                        continue;
                    }

                    // Gap oltre lo stop: l'uscita avviene all'apertura della candela, non al prezzo di stop
                    var exitPrice = hitStop
                        ? (trade.IsLong ? Math.Min(candle.Open, stop) : Math.Max(candle.Open, stop))
                        : trade.TargetPrice;
                    var trailed = stop != trade.StopLoss;
                    var profitCalc = _riskManager.CalculateProfitAndTaxes(
                        trade.EntryPrice, exitPrice, trade.PositionSize, trade.IsLong);
                    var profit = profitCalc.NetProfitBeforeTax; // tasse sul saldo netto del periodo, non per trade
                    var profitPercent = profit / (trade.EntryPrice * trade.PositionSize) * 100;

                    var reason = hitStop ? (trailed ? "Trailing stop" : "Stop loss") : "Target";
                    _reportingService.ClosePaperTrade(trade, exitPrice, profit, profitPercent, reason);
                    Console.WriteLine($"   {(profit > 0 ? "✅" : "❌")} Chiuso {trade.Symbol} {(trade.IsLong ? "LONG" : "SHORT")} per {reason.ToLowerInvariant()}: €{profit:F2} ({profitPercent:F2}%)");
                    closed++;
                    break;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   ⚠️  {trade.Symbol} (gestione trade aperto): {ex.Message}");
            }
        }

        return closed;
    }

    // Etichette leggibili per la diagnostica dei motivi di scarto.
    private static string RejectionLabel(RejectionReason reason) => reason switch
    {
        RejectionReason.InsufficientData => "Strategia: dati insufficienti per il calcolo",
        RejectionReason.TrendNotAligned => "Strategia: trend non allineato",
        RejectionReason.NoVolumeData => "Strategia: volume assente",
        RejectionReason.VolumeInsufficient => "Strategia: volume insufficiente",
        RejectionReason.CandleNotStrong => "Strategia: candela non conferma la direzione dell'incrocio",
        RejectionReason.PriceVsEma10 => "Strategia: prezzo non conferma vs EMA10",
        RejectionReason.RsiExtreme => "Strategia: RSI non coerente o estremo",
        RejectionReason.NoBreakout => "Strategia: nessun incrocio della SMA200",
        RejectionReason.MaxConcurrentTrades => "Risk Manager: troppi trade aperti simultaneamente",
        RejectionReason.ProfitBelowCommissions => "Risk Manager: profitto non copre commissioni",
        RejectionReason.RiskRewardTooLow => "Risk Manager: rapporto rischio/rendimento insufficiente",
        RejectionReason.StopLossError => "Stop non valido o troppo largo",
        RejectionReason.Sideways => "Strategia: moneta laterale (entro il 3% dalla EMA5)",
        RejectionReason.AgainstBtcRegime => "Strategia: long contro il regime BTC",
        _ => "Scarto non classificato"
    };

    private decimal CalculateVolatility(List<Candle> candles)
    {
        if (candles.Count < 20)
            return 0.02m;

        var closes = candles.TakeLast(20).Select(c => c.Close).ToList();
        var returns = new List<decimal>();

        for (int i = 1; i < closes.Count; i++)
        {
            returns.Add((closes[i] - closes[i - 1]) / closes[i - 1]);
        }

        var avg = returns.Average();
        var variance = returns.Sum(r => (r - avg) * (r - avg)) / returns.Count;
        var stdDev = (decimal)Math.Sqrt((double)variance);

        return Math.Max(0.01m, Math.Min(stdDev, 0.08m));
    }
}
