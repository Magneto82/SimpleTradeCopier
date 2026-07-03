#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Data;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.DrawingTools;
#endregion

namespace NinjaTrader.NinjaScript.Indicators
{
    public class MGN_TradeCopier : Indicator
    {
        #region Private Variables

        private Chart chartWindow;
        private ChartTrader chartTrader;
        private Grid chartTraderGrid;
        private bool panelActive;

        private Grid copierButtonsGrid;
        private RowDefinition copierAddedRow;
        private Button copyButton;
        private TextBlock statusText;

        private bool isCopyEnabled = false;

        private Account masterAccount = null;
        private List<Account> followerAccounts = new List<Account>();

        private int totalOrdersCopied = 0;
        private int successfulOrders = 0;
        private int failedOrders = 0;
        private DateTime? lastCopyTime = null;

        private object lockObject = new object();

        // Order replication tracking: master OrderId -> mapping
        class OrderMapping
        {
            public string MasterOrderId;
            public Instrument Instrument;
            public OrderAction OrderAction;
            public OrderType OrderType;
            public int Quantity;
            public double LimitPrice;
            public double StopPrice;
            public TimeInForce Tif;
            public Dictionary<string, Order> FollowerOrders = new Dictionary<string, Order>(); // account.Name -> Order
        }
        private Dictionary<string, OrderMapping> orderMappings = new Dictionary<string, OrderMapping>();
        private HashSet<string> processedMasterOrderIds = new HashSet<string>();

        // Order types that should be replicated (everything except Market — Market is handled by command forwarding)
        private static readonly HashSet<OrderType> ReplicatableOrderTypes = new HashSet<OrderType>
        {
            OrderType.Limit,
            OrderType.StopLimit,
            OrderType.StopMarket,
            OrderType.MIT
        };

        // Follower order name prefix
        private const string OrderPrefix = "MGNTC";

        #endregion

        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description = @"MGN Trade Copier — forwards hotkey commands (BuyAsk, SellBid, MinTP, CloseAll) from master to follower accounts, and replicates manual limit, stop-limit, stop-market, MIT and LIT orders including ATM TP/SL.";
                Name = "MGN Trade Copier";
                Calculate = Calculate.OnBarClose;
                IsOverlay = true;
                DisplayInDataBox = false;
                DrawOnPricePanel = false;
                DrawHorizontalGridLines = true;
                DrawVerticalGridLines = true;
                PaintPriceMarkers = false;
                ScaleJustification = ScaleJustification.Right;
                IsSuspendedWhileInactive = false;

                CopyAllInstruments = true;
                UseQuantityMultiplier = false;
                QuantityMultiplier = 1.0;
                MaxQuantityPerAccount = 100;
                ShowStatistics = true;
                LogToOutput = true;
            }
            else if (State == State.Configure)
            {
                isCopyEnabled = false;
                ClearData();
            }
            else if (State == State.DataLoaded)
            {
                InitializeAccounts();
                MGN_LocalHotkeys.CommandExecuted += OnHotkeyCommand;
            }
            else if (State == State.Historical)
            {
                if (ChartControl != null)
                {
                    ChartControl.Dispatcher.InvokeAsync(() =>
                    {
                        CreateWPFControls();
                    });
                }
            }
            else if (State == State.Terminated)
            {
                MGN_LocalHotkeys.CommandExecuted -= OnHotkeyCommand;

                if (ChartControl != null)
                {
                    ChartControl.Dispatcher.InvokeAsync(() =>
                    {
                        DisposeWPFControls();
                    });
                }
                CleanupResources();
            }
        }

        #region WPF Controls

        private void CreateWPFControls()
        {
            chartWindow = Window.GetWindow(ChartControl.Parent) as Chart;
            if (chartWindow == null) return;

            chartTrader = chartWindow.FindFirst("ChartWindowChartTraderControl") as ChartTrader;
            if (chartTrader == null) return;

            chartTraderGrid = chartTrader.Content as Grid;
            if (chartTraderGrid == null) return;

            InsertWPFControls();
        }

        private void InsertWPFControls()
        {
            if (panelActive) return;
            if (chartTraderGrid == null) return;

            copierAddedRow = new RowDefinition { Height = new GridLength(60) };
            chartTraderGrid.RowDefinitions.Add(copierAddedRow);

            copierButtonsGrid = new Grid
            {
                Name = "MGNTradeCopierButtonsGrid",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(2, 5, 2, 0)
            };

            copierButtonsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            copierButtonsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            copierButtonsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            copierButtonsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            copyButton = new Button
            {
                Name = "MGNTradeCopierButton",
                Content = "COPY OFF",
                Foreground = Brushes.White,
                Background = Brushes.Maroon,
                FontWeight = FontWeights.Bold,
                FontSize = 11,
                Height = 25,
                Margin = new Thickness(2, 0, 2, 2),
                ToolTip = "Click to enable/disable trade copying"
            };
            copyButton.Click += OnCopyButtonClick;
            Grid.SetRow(copyButton, 0);
            Grid.SetColumn(copyButton, 0);
            Grid.SetColumnSpan(copyButton, 2);
            copierButtonsGrid.Children.Add(copyButton);

            string modeText = CopyAllInstruments ? "All" : "Chart";
            string statusString = $"M:{(masterAccount != null ? masterAccount.Name.Substring(0, Math.Min(8, masterAccount.Name.Length)) : "None")} | F:{followerAccounts.Count} | {modeText}";

            statusText = new TextBlock
            {
                Name = "MGNTradeCopierStatus",
                Text = statusString,
                Foreground = Brushes.Gray,
                FontSize = 9,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(2, 2, 2, 0),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center
            };
            Grid.SetRow(statusText, 1);
            Grid.SetColumn(statusText, 0);
            Grid.SetColumnSpan(statusText, 2);
            copierButtonsGrid.Children.Add(statusText);

            chartTraderGrid.Children.Add(copierButtonsGrid);
            Grid.SetRow(copierButtonsGrid, chartTraderGrid.RowDefinitions.Count - 1);
            Grid.SetColumn(copierButtonsGrid, 0);

            panelActive = true;
            LogMessage("MGN Trade Copier panel initialized in ChartTrader");
        }

        private void RemoveWPFControls()
        {
            if (!panelActive) return;

            if (copyButton != null)
                copyButton.Click -= OnCopyButtonClick;

            if (chartTraderGrid != null && copierButtonsGrid != null)
                chartTraderGrid.Children.Remove(copierButtonsGrid);

            if (chartTraderGrid != null && copierAddedRow != null)
                chartTraderGrid.RowDefinitions.Remove(copierAddedRow);

            copierButtonsGrid = null;
            copierAddedRow = null;
            copyButton = null;
            statusText = null;
            panelActive = false;
        }

        private void DisposeWPFControls()
        {
            RemoveWPFControls();
            chartWindow = null;
            chartTrader = null;
            chartTraderGrid = null;
        }

        #endregion

        #region Initialization

        private void ClearData()
        {
            totalOrdersCopied = 0;
            successfulOrders = 0;
            failedOrders = 0;
            lastCopyTime = null;
            lock (lockObject)
            {
                orderMappings.Clear();
                processedMasterOrderIds.Clear();
            }
        }

        private void InitializeAccounts()
        {
            followerAccounts.Clear();

            string[] followerNames = new string[]
            {
                Account1, Account2, Account3, Account4, Account5,
                Account6, Account7, Account8, Account9, Account10,
                Account11, Account12, Account13, Account14, Account15,
                Account16, Account17, Account18, Account19, Account20
            };

            lock (Account.All)
            {
                if (!string.IsNullOrEmpty(MasterAccountName))
                {
                    masterAccount = Account.All.FirstOrDefault(a => a.Name == MasterAccountName);
                    if (masterAccount != null)
                    {
                        masterAccount.OrderUpdate += OnMasterOrderUpdate;
                        LogMessage($"Master account connected: {masterAccount.Name}");
                    }
                    else
                    {
                        LogMessage($"WARNING: Master account '{MasterAccountName}' not found!");
                    }
                }

                for (int i = 0; i < followerNames.Length; i++)
                {
                    string accName = followerNames[i];
                    if (!string.IsNullOrEmpty(accName))
                    {
                        Account acc = Account.All.FirstOrDefault(a => a.Name == accName);
                        if (acc != null && acc != masterAccount)
                        {
                            followerAccounts.Add(acc);
                            LogMessage($"Follower account {i + 1} connected: {acc.Name}");
                        }
                    }
                }
            }

            LogMessage($"Initialization complete. Master: {(masterAccount != null ? "Yes" : "No")}, Followers: {followerAccounts.Count}");
        }

        private void CleanupResources()
        {
            isCopyEnabled = false;
            if (masterAccount != null)
                masterAccount.OrderUpdate -= OnMasterOrderUpdate;
            followerAccounts.Clear();
            lock (lockObject)
            {
                orderMappings.Clear();
                processedMasterOrderIds.Clear();
            }
        }

        #endregion

        #region Hotkey Command Handling

        private void OnHotkeyCommand(object sender, HotkeyCommandEventArgs e)
        {
            if (!isCopyEnabled) return;
            if (masterAccount == null) return;

            if (e.AccountName != masterAccount.Name)
            {
                LogMessage($"Skipping command {e.Command}: account '{e.AccountName}' != master '{masterAccount.Name}'");
                return;
            }

            if (!CopyAllInstruments && e.InstrumentFullName != Instrument?.FullName)
                return;

            Instrument targetInstrument = ResolveInstrument(e.InstrumentFullName);
            if (targetInstrument == null)
            {
                LogMessage($"WARNING: Could not resolve instrument '{e.InstrumentFullName}' for command {e.Command}");
                return;
            }

            LogMessage($"Hotkey command received: {e.Command} offset={e.OffsetTicks} qty={e.Quantity} instr={e.InstrumentFullName}");

            // IMPORTANT — avoid double execution on followers.
            // BuyAsk / SellBid / MinTP all create a REAL order on the master account:
            //   - the Buy-Ask / Sell-Bid Chart Trader buttons submit a LIMIT order at ask/bid,
            //   - MinTP submits a LIMIT take-profit order.
            // Those master orders already flow through OnMasterOrderUpdate and get mirrored to the
            // followers by the order-replication path. If we ALSO forwarded them here we would submit
            // a SECOND set of follower orders — i.e. double the quantity (master qty 1 -> follower 2,
            // qty 2 -> follower 4). That is exactly the reported bug. Pressing the button directly
            // (no command event) only triggers replication, which is why it produced the correct qty.
            // So replication is the single source of truth for anything that produces a master order;
            // we only forward CloseAll, because the master's flatten is a Market close (skipped by
            // replication) and each follower must flatten its OWN position.
            switch (e.Command)
            {
                case HotkeyCommand.CloseAll:
                    ForwardCloseAll(targetInstrument);
                    break;

                case HotkeyCommand.BuyAsk:
                case HotkeyCommand.SellBid:
                case HotkeyCommand.MinTP:
                case HotkeyCommand.MinTP2:
                case HotkeyCommand.MinTP3:
                    // Intentionally NOT forwarded — handled by OnMasterOrderUpdate replication.
                    // Forwarding here would double the follower quantity.
                    LogMessage($"Command {e.Command} not forwarded (replication handles it — forwarding would double the qty).");
                    break;
            }

            lastCopyTime = DateTime.Now;
            if (ChartControl != null)
            {
                ChartControl.Dispatcher.InvokeAsync(() => UpdateStatusDisplay());
            }
        }

        private void ForwardBuyAsk(Instrument instrument, int sourceQuantity)
        {
            int qty = CalculateQuantity(sourceQuantity > 0 ? sourceQuantity : 1);
            double askPrice = GetCurrentAsk();
            if (askPrice <= 0)
            {
                LogMessage("WARNING: GetCurrentAsk() returned 0, falling back to market order");
                foreach (var f in followerAccounts)
                    SendMarketOrder(f, instrument, OrderAction.Buy, qty, "BuyAsk");
                return;
            }
            foreach (var f in followerAccounts)
                SendLimitOrder(f, instrument, OrderAction.Buy, qty, askPrice, TimeInForce.Day, "BuyAsk");
        }

        private void ForwardSellBid(Instrument instrument, int sourceQuantity)
        {
            int qty = CalculateQuantity(sourceQuantity > 0 ? sourceQuantity : 1);
            double bidPrice = GetCurrentBid();
            if (bidPrice <= 0)
            {
                LogMessage("WARNING: GetCurrentBid() returned 0, falling back to market order");
                foreach (var f in followerAccounts)
                    SendMarketOrder(f, instrument, OrderAction.Sell, qty, "SellBid");
                return;
            }
            foreach (var f in followerAccounts)
                SendLimitOrder(f, instrument, OrderAction.Sell, qty, bidPrice, TimeInForce.Day, "SellBid");
        }

        private void ForwardMinTP(Instrument instrument, int offsetTicks, int source)
        {
            string tag = "MinTP" + (source > 1 ? source.ToString() : "");
            foreach (var f in followerAccounts)
            {
                try
                {
                    ApplyMinTakeProfitOnAccount(f, instrument, offsetTicks, tag);
                }
                catch (Exception ex)
                {
                    LogMessage($"ERROR MinTP on {f.Name}: {ex.Message}");
                    failedOrders++;
                }
            }
        }

        private void ForwardCloseAll(Instrument instrument)
        {
            foreach (var f in followerAccounts)
            {
                try
                {
                    f.Flatten(new Instrument[] { instrument });
                    LogMessage($"CloseAll: flattened {f.Name} for {instrument.FullName}");
                    totalOrdersCopied++;
                    successfulOrders++;
                }
                catch (Exception ex)
                {
                    LogMessage($"ERROR CloseAll on {f.Name}: {ex.Message}");
                    failedOrders++;
                }
            }
        }

        #endregion

        #region MinTP Logic (adapted from MGN_LocalHotkeys)

        private void ApplyMinTakeProfitOnAccount(Account account, Instrument instrument, int offsetTicks, string tag)
        {
            if (offsetTicks <= 0)
            {
                LogMessage($"{tag}: offsetTicks must be > 0");
                return;
            }

            Position position;
            lock (account.Positions)
            {
                position = account.Positions.FirstOrDefault(p => p.Instrument == instrument);
                if (position == null)
                    position = account.Positions.FirstOrDefault(p => string.Equals(p.Instrument?.FullName, instrument.FullName, StringComparison.Ordinal));
            }

            if (position == null || position.MarketPosition == MarketPosition.Flat)
            {
                LogMessage($"{tag}: no open position for {instrument.FullName} on {account.Name}");
                return;
            }

            double tickSize = instrument.MasterInstrument.TickSize;
            if (tickSize <= 0) tickSize = position.Instrument.MasterInstrument.TickSize;

            double entry  = position.AveragePrice;
            bool   isLong = position.MarketPosition == MarketPosition.Long;
            double tpRaw  = isLong ? entry + offsetTicks * tickSize : entry - offsetTicks * tickSize;
            double tpPrice = instrument.MasterInstrument.RoundToTickSize(tpRaw);

            OrderAction closeAction = isLong ? OrderAction.Sell : OrderAction.BuyToCover;
            int         posQty      = position.Quantity;

            LogMessage($"{tag} on {account.Name}: pos={position.MarketPosition}x{posQty} entry={entry} tpPrice={tpPrice} action={closeAction}");

            List<Order> tpOrders = new List<Order>();
            lock (account.Orders)
            {
                foreach (Order order in account.Orders)
                {
                    bool instrMatch = order.Instrument == instrument
                        || string.Equals(order.Instrument?.FullName, instrument.FullName, StringComparison.Ordinal);
                    if (!instrMatch) continue;
                    if (order.OrderType != OrderType.Limit) continue;
                    if (order.OrderAction != closeAction) continue;

                    OrderState st = order.OrderState;
                    if (st != OrderState.Working && st != OrderState.Accepted && st != OrderState.PartFilled)
                        continue;

                    tpOrders.Add(order);
                }
            }

            int coveredQty = 0;
            foreach (Order o in tpOrders)
                coveredQty += Math.Max(0, o.Quantity - o.Filled);

            if (tpOrders.Count > 0)
            {
                foreach (Order o in tpOrders)
                    o.LimitPriceChanged = tpPrice;
                account.Change(tpOrders.ToArray());
                LogMessage($"{tag} on {account.Name}: moved {tpOrders.Count} existing TP order(s) to {tpPrice}");
            }

            int deficit = Math.Max(0, posQty - coveredQty);
            if (deficit > 0)
            {
                string orderName = $"{OrderPrefix}_{tag}_{DateTime.Now.Ticks}";
                Order newTp = account.CreateOrder(
                    instrument,
                    closeAction,
                    OrderType.Limit,
                    OrderEntry.Manual,
                    TimeInForce.Gtc,
                    deficit,
                    tpPrice,
                    0,
                    string.Empty,
                    orderName,
                    NinjaTrader.Core.Globals.MaxDate,
                    null);

                account.Submit(new[] { newTp });
                totalOrdersCopied++;
                successfulOrders++;
                LogMessage($"{tag} on {account.Name}: created TP {closeAction} {deficit} @ {tpPrice} (entry {entry}, {offsetTicks} ticks)");
            }
            else if (tpOrders.Count == 0)
            {
                LogMessage($"{tag} on {account.Name}: nothing to do (pos {posQty} vs covered {coveredQty})");
            }
        }

        #endregion

        #region Order Monitoring (Manual & ATM Order Replication)

        private void OnMasterOrderUpdate(object sender, OrderEventArgs e)
        {
            if (!isCopyEnabled) return;
            if (masterAccount == null) return;
            if (e.Order == null) return;
            if (e.Order.Account != masterAccount) return;

            Instrument instr = e.Order.Instrument;
            if (!ShouldProcessInstrument(instr)) return;

            // Skip orders we created on followers (shouldn't happen on master, but defensive)
            if (e.Order.Name != null && e.Order.Name.StartsWith(OrderPrefix))
                return;

            // Skip Market orders — those are handled by command forwarding (BuyAsk/SellBid via events)
            if (e.Order.OrderType == OrderType.Market)
                return;

            // Use OrderId, or fall back to Name, or generated key — never skip
            string orderId = !string.IsNullOrEmpty(e.Order.OrderId) ? e.Order.OrderId
                            : !string.IsNullOrEmpty(e.Order.Name) ? e.Order.Name
                            : "gen_" + e.Order.GetHashCode().ToString();

            LogMessage($"OrderUpdate: name='{e.Order.Name}' id='{e.Order.OrderId}' type={e.Order.OrderType} state={e.Order.OrderState} action={e.Order.OrderAction} qty={e.Order.Quantity} limit={e.Order.LimitPrice} stop={e.Order.StopPrice} key='{orderId}'");

            lock (lockObject)
            {
                // Periodic cleanup: prevent unbounded growth of processed IDs
                if (processedMasterOrderIds.Count > 500)
                {
                    processedMasterOrderIds.Clear();
                    foreach (var key in orderMappings.Keys)
                        processedMasterOrderIds.Add(key);
                }

                // Replicate when order is in a non-terminal state (PendingSubmit, Accepted, Working, PartFilled)
                if (ReplicatableOrderTypes.Contains(e.Order.OrderType) &&
                    (e.Order.OrderState == OrderState.Working ||
                     e.Order.OrderState == OrderState.Accepted ||
                     e.Order.OrderState == OrderState.PartFilled))
                {
                    if (processedMasterOrderIds.Contains(orderId))
                    {
                        // Already seen — check for price changes (limit or stop)
                        if (orderMappings.ContainsKey(orderId))
                        {
                            var mapping = orderMappings[orderId];
                            bool needsUpdate = false;

                            if (e.Order.LimitPrice != mapping.LimitPrice && e.Order.LimitPrice > 0)
                            {
                                mapping.LimitPrice = e.Order.LimitPrice;
                                needsUpdate = true;
                            }
                            if (e.Order.StopPrice != mapping.StopPrice && e.Order.StopPrice > 0)
                            {
                                mapping.StopPrice = e.Order.StopPrice;
                                needsUpdate = true;
                            }

                            if (needsUpdate)
                                UpdateFollowerOrders(mapping);
                        }
                        return;
                    }

                    // New non-market order on master — replicate on followers
                    processedMasterOrderIds.Add(orderId);
                    LogMessage($"NEW ORDER — replicating: key='{orderId}' type={e.Order.OrderType} state={e.Order.OrderState}");
                    ReplicateOrder(e.Order, orderId);
                }
                else if (e.Order.OrderState == OrderState.Cancelled ||
                         e.Order.OrderState == OrderState.Filled ||
                         e.Order.OrderState == OrderState.Rejected)
                {
                    if (orderMappings.ContainsKey(orderId))
                    {
                        var mapping = orderMappings[orderId];
                        if (e.Order.OrderState == OrderState.Cancelled || e.Order.OrderState == OrderState.Rejected)
                        {
                            CancelFollowerOrders(mapping);
                        }
                        // If filled on master, leave follower orders working (they may fill too)
                        orderMappings.Remove(orderId);
                    }
                }
            }
        }

        private void ReplicateOrder(Order masterOrder, string orderId)
        {
            Instrument instr = masterOrder.Instrument;
            OrderAction action = masterOrder.OrderAction;
            OrderType otype = masterOrder.OrderType;
            int qty = CalculateQuantity(masterOrder.Quantity);
            double limitPrice = masterOrder.LimitPrice;
            double stopPrice = masterOrder.StopPrice;
            TimeInForce tif = masterOrder.TimeInForce;

            LogMessage($"ReplicateOrder START: instr={instr.FullName} action={action} type={otype} qty={qty} limit={limitPrice} stop={stopPrice} tif={tif} (master: {masterOrder.Name})");

            var mapping = new OrderMapping
            {
                MasterOrderId = orderId,
                Instrument = instr,
                OrderAction = action,
                OrderType = otype,
                Quantity = qty,
                LimitPrice = limitPrice,
                StopPrice = stopPrice,
                Tif = tif
            };

            foreach (var f in followerAccounts)
            {
                try
                {
                    string orderName = $"{OrderPrefix}_{otype}_{orderId}_{f.Name}";
                    LogMessage($"  -> CreateOrder on {f.Name}: type={otype} qty={qty} limit={limitPrice} stop={stopPrice}");

                    Order followerOrder = f.CreateOrder(
                        instr,
                        action,
                        otype,
                        OrderEntry.Manual,
                        tif,
                        qty,
                        limitPrice,
                        stopPrice,
                        string.Empty,
                        orderName,
                        NinjaTrader.Core.Globals.MaxDate,
                        null);

                    f.Submit(new[] { followerOrder });
                    mapping.FollowerOrders[f.Name] = followerOrder;
                    totalOrdersCopied++;
                    successfulOrders++;
                    LogMessage($"  -> OK on {f.Name}: {action} {qty} limit={limitPrice} stop={stopPrice}");
                }
                catch (Exception ex)
                {
                    LogMessage($"  -> ERROR on {f.Name}: {ex.Message}");
                    LogMessage($"  -> Stack: {ex.StackTrace}");
                    failedOrders++;
                }
            }

            orderMappings[orderId] = mapping;
            LogMessage($"ReplicateOrder DONE: key='{orderId}' — {mapping.FollowerOrders.Count}/{followerAccounts.Count} followers");
        }

        private void UpdateFollowerOrders(OrderMapping mapping)
        {
            double roundedLimit = mapping.LimitPrice > 0
                ? mapping.Instrument.MasterInstrument.RoundToTickSize(mapping.LimitPrice) : 0;
            double roundedStop = mapping.StopPrice > 0
                ? mapping.Instrument.MasterInstrument.RoundToTickSize(mapping.StopPrice) : 0;

            foreach (var kvp in mapping.FollowerOrders)
            {
                string accName = kvp.Key;
                Order fo = kvp.Value;
                Account acc = followerAccounts.FirstOrDefault(a => a.Name == accName);
                if (acc == null) continue;

                try
                {
                    if (fo.OrderState == OrderState.Working || fo.OrderState == OrderState.Accepted || fo.OrderState == OrderState.PartFilled)
                    {
                        if (roundedLimit > 0)
                            fo.LimitPriceChanged = roundedLimit;
                        if (roundedStop > 0)
                            fo.StopPriceChanged = roundedStop;
                        acc.Change(new[] { fo });
                        LogMessage($"Updated order on {accName}: limit={roundedLimit} stop={roundedStop}");
                    }
                }
                catch (Exception ex)
                {
                    LogMessage($"ERROR changing order on {accName}: {ex.Message}");
                }
            }
        }

        private void CancelFollowerOrders(OrderMapping mapping)
        {
            foreach (var kvp in mapping.FollowerOrders)
            {
                string accName = kvp.Key;
                Order fo = kvp.Value;
                Account acc = followerAccounts.FirstOrDefault(a => a.Name == accName);
                if (acc == null) continue;

                try
                {
                    if (fo.OrderState == OrderState.Working || fo.OrderState == OrderState.Accepted || fo.OrderState == OrderState.PartFilled)
                    {
                        acc.Cancel(new[] { fo });
                        LogMessage($"Cancelled order on {accName}: {fo.Name}");
                    }
                }
                catch (Exception ex)
                {
                    LogMessage($"ERROR cancelling order on {accName}: {ex.Message}");
                }
            }
        }

        #endregion

        #region Order Creation

        private void SendLimitOrder(Account acc, Instrument instrument, OrderAction action, int quantity, double limitPrice, TimeInForce tif, string tag)
        {
            if (!isCopyEnabled) return;
            if (acc == null) return;

            try
            {
                double roundedPrice = instrument.MasterInstrument.RoundToTickSize(limitPrice);
                string orderName = $"{OrderPrefix}_{tag}_{DateTime.Now.Ticks}";

                Order newOrder = acc.CreateOrder(
                    instrument,
                    action,
                    OrderType.Limit,
                    OrderEntry.Manual,
                    tif,
                    quantity,
                    roundedPrice,
                    0,
                    string.Empty,
                    orderName,
                    NinjaTrader.Core.Globals.MaxDate,
                    null);

                acc.Submit(new[] { newOrder });
                totalOrdersCopied++;
                successfulOrders++;
                LogMessage($"Limit order sent to {acc.Name}: {action} {quantity} @ {roundedPrice} ({tag})");
            }
            catch (Exception ex)
            {
                failedOrders++;
                LogMessage($"Failed to send limit order to {acc.Name}: {ex.Message}");
            }
        }

        private void SendMarketOrder(Account acc, Instrument instrument, OrderAction action, int quantity, string tag)
        {
            if (!isCopyEnabled) return;
            if (acc == null) return;

            try
            {
                string orderName = $"{OrderPrefix}_{tag}_{DateTime.Now.Ticks}";

                Order newOrder = acc.CreateOrder(
                    instrument,
                    action,
                    OrderType.Market,
                    OrderEntry.Manual,
                    TimeInForce.Day,
                    quantity,
                    0,
                    0,
                    string.Empty,
                    orderName,
                    NinjaTrader.Core.Globals.MaxDate,
                    null);

                acc.Submit(new[] { newOrder });
                totalOrdersCopied++;
                successfulOrders++;
                LogMessage($"Market order sent to {acc.Name}: {action} {quantity} ({tag})");
            }
            catch (Exception ex)
            {
                failedOrders++;
                LogMessage($"Failed to send market order to {acc.Name}: {ex.Message}");
            }
        }

        #endregion

        #region UI

        private void OnCopyButtonClick(object sender, RoutedEventArgs e)
        {
            isCopyEnabled = !isCopyEnabled;

            ChartControl.Dispatcher.InvokeAsync(() =>
            {
                if (copyButton != null)
                {
                    if (isCopyEnabled)
                    {
                        copyButton.Content = "COPYING";
                        copyButton.Background = Brushes.DarkGreen;
                        LogMessage("Trade copying ENABLED");
                    }
                    else
                    {
                        copyButton.Content = "COPY OFF";
                        copyButton.Background = Brushes.Maroon;
                        LogMessage("Trade copying DISABLED");
                    }
                }
                UpdateStatusDisplay();
            });
        }

        private void UpdateStatusDisplay()
        {
            if (statusText == null) return;

            string modeText = CopyAllInstruments ? "All" : "Chart";
            string masterShort = masterAccount != null ? masterAccount.Name.Substring(0, Math.Min(8, masterAccount.Name.Length)) : "None";

            string statusString;
            if (ShowStatistics && lastCopyTime.HasValue)
            {
                statusString = $"M:{masterShort} | F:{followerAccounts.Count} | {modeText}\nCopied:{totalOrdersCopied} OK:{successfulOrders} Fail:{failedOrders}";
            }
            else
            {
                statusString = $"M:{masterShort} | F:{followerAccounts.Count} | {modeText}";
            }

            statusText.Text = statusString;
            statusText.Foreground = isCopyEnabled ? Brushes.LimeGreen : Brushes.Gray;
        }

        #endregion

        #region Helpers

        private bool ShouldProcessInstrument(Instrument orderInstrument)
        {
            if (CopyAllInstruments) return true;
            return orderInstrument == Instrument;
        }

        private int CalculateQuantity(int sourceQuantity)
        {
            int quantity = sourceQuantity;
            if (UseQuantityMultiplier)
                quantity = (int)Math.Round(sourceQuantity * QuantityMultiplier);
            quantity = Math.Max(1, quantity);
            quantity = Math.Min(quantity, MaxQuantityPerAccount);
            return quantity;
        }

        private Instrument ResolveInstrument(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            if (Instrument != null && Instrument.FullName == fullName) return Instrument;

            lock (Account.All)
            {
                foreach (Account acc in Account.All)
                {
                    lock (acc.Orders)
                    {
                        foreach (Order o in acc.Orders)
                        {
                            if (o.Instrument != null && o.Instrument.FullName == fullName)
                                return o.Instrument;
                        }
                    }
                    lock (acc.Positions)
                    {
                        foreach (Position p in acc.Positions)
                        {
                            if (p.Instrument != null && p.Instrument.FullName == fullName)
                                return p.Instrument;
                        }
                    }
                }
            }
            return null;
        }

        private void LogMessage(string message)
        {
            if (LogToOutput)
            {
                Print($"[MGNTradeCopier] {DateTime.Now:HH:mm:ss} - {message}");
            }
        }

        public override string DisplayName
        {
            get { return "MGN Trade Copier"; }
        }

        #endregion

        protected override void OnBarUpdate()
        {
        }

        #region Properties

        [NinjaScriptProperty]
        [Display(Name = "Master Account (Copy From)", Order = 1, GroupName = "1. Master Account")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string MasterAccountName { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 1", Order = 1, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account1 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 2", Order = 2, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account2 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 3", Order = 3, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account3 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 4", Order = 4, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account4 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 5", Order = 5, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account5 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 6", Order = 6, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account6 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 7", Order = 7, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account7 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 8", Order = 8, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account8 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 9", Order = 9, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account9 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 10", Order = 10, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account10 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 11", Order = 11, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account11 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 12", Order = 12, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account12 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 13", Order = 13, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account13 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 14", Order = 14, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account14 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 15", Order = 15, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account15 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 16", Order = 16, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account16 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 17", Order = 17, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account17 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 18", Order = 18, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account18 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 19", Order = 19, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account19 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Follower 20", Order = 20, GroupName = "2. Follower Accounts")]
        [TypeConverter(typeof(AccountNameConverter))]
        public string Account20 { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Copy All Instruments", Description = "When enabled, copies trades for all instruments from master account. When disabled, only copies trades for the current chart instrument.", Order = 1, GroupName = "3. Settings")]
        public bool CopyAllInstruments { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Use Quantity Multiplier", Order = 2, GroupName = "3. Settings")]
        public bool UseQuantityMultiplier { get; set; }

        [NinjaScriptProperty]
        [Range(0.1, 10.0)]
        [Display(Name = "Quantity Multiplier", Order = 3, GroupName = "3. Settings")]
        public double QuantityMultiplier { get; set; }

        [NinjaScriptProperty]
        [Range(1, 1000)]
        [Display(Name = "Max Quantity Per Account", Order = 4, GroupName = "3. Settings")]
        public int MaxQuantityPerAccount { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Show Statistics", Order = 5, GroupName = "3. Settings")]
        public bool ShowStatistics { get; set; }

        [NinjaScriptProperty]
        [Display(Name = "Log to Output Window", Order = 6, GroupName = "3. Settings")]
        public bool LogToOutput { get; set; }

        #endregion
    }
}
