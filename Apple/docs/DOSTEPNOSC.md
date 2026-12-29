# Kontrakt dostępności Proactiview dla Apple

## Zasady

1. Każdy ekran ma jeden zwięzły tytuł nawigacyjny. Nagłówki służą wyłącznie do rzeczywistych sekcji.
2. Pola mają jawne etykiety dostępności. Placeholder nie jest nazwą pola.
3. Elementy interaktywne mają co najmniej 44×44 pkt i działają z VoiceOver, Voice Control oraz klawiaturą.
4. Wartość i stan kontrolki są oddzielone od jej nazwy, na przykład „Kamera, włączona”.
5. Zmiany połączenia są ogłaszane raz. Częściowe fragmenty transkrypcji nie przejmują fokusu i nie zalewają kolejki mowy.
6. Kompletna wiadomość transkryptu jest jednym elementem dostępności z nadawcą jako nazwą i treścią jako wartością.
7. Po zamknięciu arkusza fokus wraca do kontrolki, która go otworzyła. Po błędzie trafia do komunikatu błędu lub pierwszego pola wymagającego poprawy.
8. Kolor, dźwięk i animacja nigdy nie są jedynym nośnikiem informacji. Aplikacja respektuje Dynamic Type, większy kontrast i ograniczenie ruchu.
9. Kamera, mikrofon, latarka i udostępnianie ekranu mają niezależne, jednoznaczne stany oraz natychmiastowe potwierdzenie zmiany.
10. Destrukcyjne czynności mają nazwany cel i potwierdzenie, na przykład „Usuń rozmowę Próba”.

## Rozmowa i pomoc w wersji 5.3.4

- Na ekranie głównym ustaw fokus VoiceOver na „Rozpocznij rozmowę”. Wybierz czynność „Rozpocznij rozmowę bez zapisywania”. Bez VoiceOver tę samą opcję znajdziesz po przytrzymaniu przycisku lub w menu kontekstowym na Macu. Zwykła aktywacja nadal uruchamia rozmowę z historią.
- Po zestawieniu połączenia pierwsza informacja brzmi „Rozmawiasz z X.”. Przy zmianie modelu sprawdź nazwę po ponownym połączeniu. Tryb bez zapisu obowiązuje do końca rozmowy. Jej treść ma zniknąć po rozłączeniu, również po zmianie modelu. Następna zwykła rozmowa ma pojawić się w historii.
- Na iPhonie i iPadzie włącz kamerę. Jeden przełącznik wskazuje następny aparat. Po użyciu etykieta „Przełącz na aparat przedni” powinna zmienić się na „Przełącz na aparat tylny”. Rola ma wynikać z systemowego przełącznika.
- W zakładce „Pomoc i kontakt” znajdź jeden przycisk „Zgłoś problem”. Na iPhonie i iPadzie fokus powinien trafić do pustego pola „Opis problemu”. Przy pustym opisie i po wpisaniu samych spacji przejście do poczty powinno być niedostępne. Wpisz dwa wiersze. Wskazówka „Opisz, co się stało i kiedy” nie powinna stać się częścią wiadomości.
- Po polu opisu sprawdź kolejno „Dołącz logi techniczne”, „Przejdź do poczty” i „Anuluj”. Przełącznik ma wystąpić raz, z rolą i stanem nadanymi przez system. W nowym formularzu jest włączony. Wyłącz go. Sprawdź, czy wskazówka przy przejściu do poczty nie zapowiada dołączenia logów, a w treści jest sam opis i nie ma załącznika, także przy długim opisie.
- Z włączoną opcją „Dołącz logi techniczne” wybierz „Przejdź do poczty”. Sprawdź adresata, temat i opis nad wpisami technicznymi w domyślnej aplikacji pocztowej. Przy obszernym raporcie wybierz pocztę w arkuszu udostępniania i sprawdź załącznik TXT. Gdy klient nie uzupełni odbiorcy, adres jest dostępny w zakładce „Pomoc i kontakt” przy danych opiekuna wersji Apple. Na Macu przycisk od razu otwiera okno wiadomości z załącznikiem TXT.
- W raporcie z logami sprawdź podsumowanie ustawień, w tym stan dodatkowej ochrony przed echem. Data pojawia się raz na każdą dobę UTC. Przy każdym zdarzeniu sprawdź godzinę w formacie HH:mm:ss. Zdarzenia z tej samej sekundy powinny zachować kolejność. Po wyłączeniu logów na iPhonie lub iPadzie wiadomość powinna zawierać tylko wpisany opis, bez podsumowania ustawień.
- Jeżeli system nie otworzy programu pocztowego, zamknij komunikat błędu i sprawdź, czy wybór logów i opis zostały zachowane. Dopisz tekst w tym samym polu. „Anuluj” zamyka formularz i usuwa jego treść. Po powrocie fokus powinien trafić na „Zgłoś problem”. O wysłaniu wiadomości decydujesz w programie pocztowym.

## Wzorce zaczerpnięte z projektów użytkownika

- ListenSDR: jawne etykiety pól, cele 44 pkt, wartości kontrolek i ręczny przebieg VoiceOver po zmianie struktury.
- NaviLive: semantyczne łączenie statusów, nazwane czynności dostępności i kontrolowane ogłoszenia.
- AccessibleGram: stabilizacja fokusu, kolejka ogłoszeń oraz unikanie konfliktu własnej mowy aplikacji z VoiceOver.

## Minimalna macierz odbioru

- iPhone: VoiceOver, Dynamic Type 200%, orientacja pionowa i pozioma, słuchawki Bluetooth, przerwanie rozmowy telefonicznej;
- iPad: Split View i klawiatura sprzętowa;
- Mac: VoiceOver, pełny dostęp z klawiatury, zmiana źródła audio, odmowa TCC dla mikrofonu, kamery i nagrywania ekranu;
- obie platformy: brak sieci, utrata WebSocketu, limit API, przerwanie odpowiedzi wybranego modelu i wznowienie sesji.
