// Why the hub refused or failed, as data: a code and its values, never a
// sentence. A window that has its own texts builds the sentence itself; the
// present window and protocols v1 and v2 get the Russian one from Problems.
internal sealed record Problem(string Code)
{
    // Tells apart the cases of one code: "drive_root", "hub", "is_file"...
    public string? Detail { get; init; }
    // The folder or file the sentence names.
    public string? Path { get; init; }
    // The product the sentence is about, and the other one it mentions.
    public string? ProductId { get; init; }
    public string? OtherProductId { get; init; }
    // A feed error code or the text of the system.
    public string? Reason { get; init; }
}

internal static class Problems
{
    public static string Russian(Problem problem)
    {
        var name = Name(problem.ProductId);
        var other = Name(problem.OtherProductId);
        var path = problem.Path;
        return (problem.Code, problem.Detail) switch
        {
            ("FOLDER_PATH_INVALID", "not_full") => "Укажите полный путь к папке расширения.",
            ("FOLDER_PATH_INVALID", "is_file") => "Это файл, а нужна папка.",
            ("FOLDER_PATH_INVALID", "cannot_open") => "Папку не удалось открыть.",
            ("FOLDER_PATH_INVALID", "cannot_read") => "Папку не удалось прочитать целиком: " + problem.Reason,
            ("FOLDER_PATH_INVALID", "unavailable") => "Папка недоступна.",
            ("FOLDER_PATH_INVALID", _) => "Путь к папке записан неверно.",
            ("FOLDER_MISSING", _) => "Папка не найдена.",
            ("FOLDER_NETWORK", _) => "Папка на сетевом диске не подходит: хаб не может надёжно заменить её при обновлении.",
            ("FOLDER_REMOVABLE", _) => "Папка на съёмном диске не подходит: без диска расширение пропадёт из браузера. Выберите папку на этом компьютере.",
            ("FOLDER_SUBST", _) => "Диск создан командой subst. Укажите настоящий путь к папке.",
            ("FOLDER_REPARSE", "inside") => $"Внутри папки есть ссылка или точка соединения ({path}). Хаб не заменяет такие папки.",
            ("FOLDER_REPARSE", _) => $"В пути к папке есть ссылка или точка соединения ({path}). Укажите настоящую папку.",
            ("FOLDER_PROTECTED", "drive_root") => "Корень диска нельзя подключить: при обновлении хаб заменяет папку целиком.",
            ("FOLDER_PROTECTED", "profile") => WholeFolder("профиль пользователя"),
            ("FOLDER_PROTECTED", "desktop") => WholeFolder("«Рабочий стол»"),
            ("FOLDER_PROTECTED", "documents") => WholeFolder("«Документы»"),
            ("FOLDER_PROTECTED", "downloads") => WholeFolder("«Загрузки»"),
            ("FOLDER_PROTECTED", "extensions_root") => WholeFolder("общую папку расширений"),
            ("FOLDER_PROTECTED", "hub") => "Папка расширения не может лежать в папке хаба.",
            ("FOLDER_PROTECTED", "app") => $"Папка расширения не может лежать внутри программы ({path}).",
            ("FOLDER_PROTECTED", _) => $"Папка расширения не может лежать в {path}.",
            ("FOLDER_CONSENT", _) => "«Рабочий стол», «Документы» и «Загрузки» не подходят: macOS спрашивала бы доступ к ним после каждого обновления хаба. Выберите папку рядом с ними, в личной папке.",
            ("FOLDER_ONEDRIVE", "icloud") => "Папка лежит в iCloud Drive или другом облаке. Синхронизация держит файлы, и обновление сломается. Выберите обычную папку.",
            ("FOLDER_ONEDRIVE", _) => "Папка лежит в OneDrive. Синхронизация держит файлы и возвращает перенесённые папки, обновление сломается. Перенесите расширение в обычную папку.",
            ("FOLDER_OTHER_PRODUCT", _) => $"Эта папка пересекается с папкой расширения {other}. У каждого расширения должна быть своя отдельная папка.",
            ("FOLDER_GIT", _) => $"Папка лежит в репозитории Git ({path}). Хаб заменяет папку целиком и не трогает рабочие копии. Подключите папку с релизной сборкой.",
            ("FOLDER_DEV_BUILD", _) => "Это dev-сборка. Хаб обновляет только релизные сборки: подключите папку с релизом.",
            ("FOLDER_NOT_EMPTY", _) => $"Папка не пуста, и расширения {name} в ней нет. Выберите пустую папку.",
            ("FOLDER_NO_MANIFEST", "unreadable") => "manifest.json в папке не читается.",
            ("FOLDER_NO_MANIFEST", _) => $"В этой папке нет расширения {name} (файла manifest.json). Подключить можно только папку, где оно уже лежит. Если его ещё нет на компьютере, нажмите «Установить».",
            ("FOLDER_NO_KEY", "damaged") => "Поле key в manifest.json испорчено.",
            ("FOLDER_NO_KEY", _) => $"В manifest.json нет поля key. Это не релизная сборка расширения {name}.",
            ("FOLDER_WRONG_EXTENSION", _) => problem.OtherProductId is null
                ? $"В этой папке другое расширение, не {name}."
                : $"В этой папке {other}, а не {name}. Подключите её в карточке {other}.",
            ("FOLDER_TOO_LARGE", _) => "В папке слишком много файлов для расширения. Проверьте, что выбрана папка расширения, а не папка выше.",
            ("FOLDER_NESTED_EXTENSION", _) => $"Внутри папки лежит ещё одно расширение ({path}). При обновлении оно пропало бы. Вынесите его в отдельную папку.",

            ("UPDATE_IN_PROGRESS", "folder") => "Нельзя сменить папку во время обновления.",
            ("UPDATE_IN_PROGRESS", "other") => "Сейчас идёт другое обновление. Повторите через минуту.",
            ("UPDATE_IN_PROGRESS", _) => "Сейчас идёт обновление. Повторите после его завершения.",
            ("HUB_UPDATING", _) => "Extension Hub обновляет себя. Повторите через минуту.",
            ("HUB_NOT_INSTALLED", _) => "Сначала установите Extension Hub: нажмите «Установить» в верхней части окна.",
            ("RECOVERY_REQUIRED", "folder") => "Прежняя папка ждёт восстановления. Сначала завершите его.",
            ("RECOVERY_REQUIRED", "damaged") => "Текущая папка расширения повреждена: оставить её нельзя.",
            ("RECOVERY_REQUIRED", _) => problem.Reason ?? "Восстановить не удалось.",
            ("RECOVERY_NOT_NEEDED", _) => "Восстановление не требуется.",
            ("CONNECT_FAILED", _) => "Не удалось подключить папку" + (problem.Reason is null ? "." : ": " + problem.Reason),
            ("NOT_CONNECTED", _) => $"Расширение {name} не подключено.",
            ("FEED_UNAVAILABLE" or "HUB_TOO_OLD", _) => "Не удалось получить сведения о выпуске: " + (problem.Reason ?? "нет ответа") + ".",
            ("ROLLBACK_UNAVAILABLE", "damaged") => "Копия прежней версии повреждена.",
            ("ROLLBACK_UNAVAILABLE", _) => "Копии прежней версии нет.",
            ("ROLLBACK_FAILED", _) => "Не удалось вернуть прежнюю версию: " + problem.Reason,
            ("PRODUCT_BUSY", "product") => $"{name}: обновление не завершено или папка ждёт восстановления. Сначала откройте Extension Hub и завершите его.",
            ("PRODUCT_BUSY", _) => "Идёт обновление Extension Hub или плеера. Повторите после его завершения.",
            ("HUB_REPLACE_DENIED", _) => "macOS не дала хабу заменить себя. Разрешите это: Системные настройки → Конфиденциальность и безопасность → Управление приложениями → Extension Hub.",
            ("HUB_INSTALL_FAILED", _) => "Не удалось установить Extension Hub: " + problem.Reason,
            _ => $"Не получилось ({problem.Code})."
        };
    }

    private static string WholeFolder(string name) =>
        $"Нельзя подключить {name} целиком: при обновлении хаб заменяет папку целиком. Выберите отдельную папку расширения.";

    private static string? Name(string? productId) => Products.Find(productId)?.Name.RussianInSentence;
}
