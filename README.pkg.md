# Jab.ViewModelFactory

Source generator, analyzers, and code fixes for reflection-free View-first MVVM with [Jab](https://github.com/pakrym/jab).

Views request `Func<..., TViewModel>` (or a custom delegate); VMF generates the factory and validates the Jab registrations at build time. Use partial **class** hosts for the simple model or partial **interface** modules for feature-oriented solutions.

Install Jab separately: `dotnet add package Jab --version 0.12.0`.

Interface modules require C# 11+ and a runtime with default interface members. Class hosts support C# 9+.

[README](https://github.com/profix898/Jab.ViewModelFactory) · [DESIGN](https://github.com/profix898/Jab.ViewModelFactory/blob/main/DESIGN.md)
