using System;
using System.Collections.Generic;
using System.Linq;

namespace TDM.Services
{
    public sealed class Notification
    {
        public string Key { get; init; } = "";
        public string Title { get; init; } = "";
        public string Description { get; init; } = "";
        public string ActionText { get; init; } = "";
        public Action? Action { get; init; }
        public string SecondaryActionText { get; init; } = "";
        public Action? SecondaryAction { get; init; }
    }

    public static class NotificationService
    {
        private static readonly object _lock = new();
        private static readonly List<Notification> _notifications = new();

        public static event Action? NotificationChanged;

        public static IReadOnlyList<Notification> GetNotifications()
        {
            lock (_lock)
            {
                return _notifications.ToList();
            }
        }

        public static void AddOrUpdate(Notification notification)
        {
            if (notification is null || string.IsNullOrWhiteSpace(notification.Key))
                return;

            lock (_lock)
            {
                var index = _notifications.FindIndex(n => n.Key == notification.Key);
                if (index >= 0)
                    _notifications[index] = notification;
                else
                    _notifications.Add(notification);
            }

            NotificationChanged?.Invoke();
        }

        public static void Remove(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            lock (_lock)
            {
                if (_notifications.RemoveAll(n => n.Key == key) == 0)
                    return;
            }

            NotificationChanged?.Invoke();
        }

        public static void Clear()
        {
            lock (_lock)
            {
                _notifications.Clear();
            }
            NotificationChanged?.Invoke();
        }
    }
}
