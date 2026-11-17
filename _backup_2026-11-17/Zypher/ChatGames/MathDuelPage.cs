using System;
using System.Collections.Generic;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using Color = Microsoft.Maui.Graphics.Color;
using Colors = Microsoft.Maui.Graphics.Colors;

namespace Zypher
{
    // Math duel: answer as many sums as you can in 30 seconds. Both players get the same questions.
    // A right answer is +1, a wrong one is -1 (never below 0).
    public class MathDuelPage : ScoreRaceBase
    {
        private class Question
        {
            public string Text;
            public int[] Choices = new int[4];
            public int Correct;               // index of the right choice
        }

        private List<Question> _questions = new List<Question>();
        private int _index;

        private readonly Label _questionLabel = new Label
        {
            TextColor = Colors.White,
            FontSize = 44,
            FontAttributes = FontAttributes.Bold,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
            Margin = new Thickness(0, 24)
        };
        private readonly Button[] _answerButtons = new Button[4];

        public MathDuelPage(int conversationId, string otherUser, string otherName, bool host, int seed)
            : base(conversationId, "math", "Math duel", otherUser, otherName, host, seed)
        {
            var grid = new Grid { Padding = new Thickness(16), RowSpacing = 12, ColumnSpacing = 12 };
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Star));
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            grid.Add(_questionLabel, 0, 0);
            Grid.SetColumnSpan(_questionLabel, 2);

            for (int i = 0; i < 4; i++)
            {
                int choice = i;
                var button = new Button
                {
                    FontSize = 28,
                    FontAttributes = FontAttributes.Bold,
                    TextColor = Accent,
                    BackgroundColor = Panel,
                    BorderColor = Edge,
                    BorderWidth = 1,
                    CornerRadius = 16
                };
                button.Clicked += (s, e) => Answer(choice);
                _answerButtons[i] = button;
                grid.Add(button, i % 2, 1 + i / 2);
            }

            InitRace(grid);
        }

        protected override double Duration => 30.0;

        protected override void BuildRound(int seed)
        {
            // The same questions on both phones: they come from the shared seed.
            var random = new Random(seed);
            _questions = new List<Question>();
            for (int i = 0; i < 60; i++)
            {
                int kind = random.Next(3);
                int a, b, answer;
                string text;
                if (kind == 0)
                {
                    a = random.Next(10, 90); b = random.Next(10, 90);
                    answer = a + b; text = a + " + " + b;
                }
                else if (kind == 1)
                {
                    a = random.Next(30, 99); b = random.Next(10, a);
                    answer = a - b; text = a + " - " + b;
                }
                else
                {
                    a = random.Next(3, 13); b = random.Next(3, 13);
                    answer = a * b; text = a + " x " + b;
                }

                var q = new Question { Text = text, Correct = random.Next(4) };
                var used = new HashSet<int> { answer };
                for (int c = 0; c < 4; c++)
                {
                    if (c == q.Correct)
                    {
                        q.Choices[c] = answer;
                        continue;
                    }
                    int wrong;
                    do
                    {
                        wrong = answer + random.Next(-12, 13);
                    } while (wrong < 0 || !used.Add(wrong));
                    q.Choices[c] = wrong;
                }
                _questions.Add(q);
            }

            _index = 0;
            ShowQuestion();
            SetButtons(false);
        }

        protected override void OnPlayStarted()
        {
            SetButtons(true);
        }

        protected override void OnPlayEnded()
        {
            SetButtons(false);
        }

        private void SetButtons(bool enabled)
        {
            foreach (Button b in _answerButtons) b.IsEnabled = enabled;
        }

        private void ShowQuestion()
        {
            Question q = _questions[Math.Min(_index, _questions.Count - 1)];
            _questionLabel.Text = q.Text + " = ?";
            for (int i = 0; i < 4; i++) _answerButtons[i].Text = q.Choices[i].ToString();
        }

        private void Answer(int choice)
        {
            if (!Playing) return;

            Question q = _questions[Math.Min(_index, _questions.Count - 1)];
            AddScore(choice == q.Correct ? 1 : -1);
            _index++;
            ShowQuestion();
        }
    }
}
