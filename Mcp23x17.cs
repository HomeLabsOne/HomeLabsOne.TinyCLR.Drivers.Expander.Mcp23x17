using System;
using System.Reflection;
using System.Threading;
using GHIElectronics.TinyCLR.Devices.Gpio;
using GHIElectronics.TinyCLR.Devices.I2c;
using GHIElectronics.TinyCLR.Devices.Spi;

namespace HomeLabsOne.TinyCLR.Drivers.Expander
{
	/// <summary>
	/// Provides GPIO control for an MCP23017 16-bit I/O expander over I2C or SPI.
	/// </summary>
	public sealed partial class Mcp23x17 : IDisposable
	{
		private const byte IoConIntPolMask = 0x02;
		private const byte IoConOdrMask = 0x04;
		private const byte IoConMirrorMask = 0x40;

		/// <summary>
		/// Represents the MCP23017 8-bit port banks.
		/// </summary>
		public enum Port : byte
		{
			/// <summary>Port A (pins 0-7).</summary>
			A = 0,
			/// <summary>Port B (pins 8-15).</summary>
			B = 1
		}

		/// <summary>
		/// Represents high-level pin configuration modes.
		/// </summary>
		public enum PinMode : byte
		{
			/// <summary>Input without internal pull-up.</summary>
			Input = 0,
			/// <summary>Push-pull output.</summary>
			Output = 1,
			/// <summary>Input with internal pull-up enabled.</summary>
			InputPullUp = 2
		}

		/// <summary>
		/// Represents a digital pin logic level.
		/// </summary>
		public enum PinLevel : byte
		{
			/// <summary>Logic low.</summary>
			Low = 0,
			/// <summary>Logic high.</summary>
			High = 1
		}

		private readonly I2cDevice i2cDevice = null!;
		private readonly SpiDevice spiDevice = null!;
		private readonly GpioPin resetPin;
		private readonly bool useSpi;
		private readonly byte i2cAddress;
		private readonly byte spiAddress;

		private MethodInfo cachedI2cWriteMethod = null!;
		private MethodInfo cachedI2cReadMethod = null!;
		private MethodInfo cachedI2cWriteReadMethod = null!;

		private readonly GpioControllerProvider provider;
		private bool disposed;

		/// <summary>
		/// Initializes a new MCP23017 instance using I2C transport.
		/// </summary>
		/// <param name="device">Configured I2C device instance.</param>
		/// <param name="address">7-bit MCP23017 I2C address.</param>
		/// <param name="resetPin">Optional hardware reset pin.</param>
		/// <param name="interruptPin">Optional MCU GPIO connected to MCP23017 interrupt output.</param>
		public Mcp23x17( I2cDevice device, byte address = 0x20, GpioPin resetPin = null!, GpioPin interruptPin = null! )
		{
			this.i2cDevice = device ?? throw new ArgumentNullException( nameof( device ) );
			this.i2cAddress = address;
			this.resetPin = resetPin;
			this.useSpi = false;

			this.provider = new GpioControllerProvider( this, interruptPin );
			this.Controller = GpioController.FromProvider( this.provider );

			this.SoftReset();
		}

		/// <summary>
		/// Initializes a new MCP23017 instance using SPI transport.
		/// </summary>
		/// <param name="device">Configured SPI device instance.</param>
		/// <param name="spiAddress">MCP23S17 hardware address bits (A2:A0).</param>
		/// <param name="resetPin">Optional hardware reset pin.</param>
		/// <param name="interruptPin">Optional MCU GPIO connected to MCP23S17 interrupt output.</param>
		public Mcp23x17( SpiDevice device, byte spiAddress, GpioPin resetPin = null!, GpioPin interruptPin = null! )
		{
			this.spiDevice = device ?? throw new ArgumentNullException( nameof( device ) );
			this.spiAddress = spiAddress;
			this.resetPin = resetPin;
			this.useSpi = true;

			this.provider = new GpioControllerProvider( this, interruptPin );
			this.Controller = GpioController.FromProvider( this.provider );

			this.SoftReset();
		}

		/// <summary>
		/// Gets a GPIO controller backed by this expander provider.
		/// </summary>
		public GpioController Controller { get; }

		/// <summary>
		/// Gets the number of available GPIO pins.
		/// </summary>
		public int PinCount { get; } = 16;

		/// <summary>
		/// Reinitializes the device registers to the driver default state.
		/// </summary>
		/// <returns><see langword="true"/> when initialization completes.</returns>
		public bool Init()
		{
			this.SoftReset();

			return true;
		}

		/// <summary>
		/// Performs hardware reset (if configured) and then reapplies software defaults.
		/// </summary>
		public void Reset()
		{
			if( this.resetPin != null )
			{
				this.resetPin.Write( GpioPinValue.Low );
				Thread.Sleep( 10 );
				this.resetPin.Write( GpioPinValue.High );
				Thread.Sleep( 10 );
			}

			this.SoftReset();
		}

		/// <summary>
		/// Opens a single expander pin through the provider-backed controller.
		/// </summary>
		/// <param name="pinNumber">Pin index from 0 to 15.</param>
		/// <returns>The opened GPIO pin instance.</returns>
		public GpioPin OpenPin( int pinNumber )
		{
			return this.Controller.OpenPin( pinNumber );
		}

		/// <summary>
		/// Opens multiple expander pins through the provider-backed controller.
		/// </summary>
		/// <param name="pinNumbers">Pin indexes from 0 to 15.</param>
		/// <returns>An array containing opened GPIO pins.</returns>
		public GpioPin[] OpenPins( params int[] pinNumbers )

		{
			return this.Controller.OpenPins( pinNumbers );
		}

		/// <summary>
		/// Attempts to open a single expander pin.
		/// </summary>
		/// <param name="pinNumber">Pin index from 0 to 15.</param>
		/// <param name="pin">When this method returns, contains the opened pin if successful.</param>
		/// <returns><see langword="true"/> if the pin was opened; otherwise <see langword="false"/>.</returns>
		public bool TryOpenPin( int pinNumber, out GpioPin pin )
		{
			return this.Controller.TryOpenPin( pinNumber, out pin );
		}

		/// <summary>
		/// Attempts to open multiple expander pins.
		/// </summary>
		/// <param name="pins">When this method returns, contains opened pins if successful.</param>
		/// <param name="pinNumbers">Pin indexes from 0 to 15.</param>
		/// <returns><see langword="true"/> if all pins were opened; otherwise <see langword="false"/>.</returns>
		public bool TryOpenPins( out GpioPin[] pins, params int[] pinNumbers )
		{
			return this.Controller.TryOpenPins( out pins, pinNumbers );
		}

		/// <summary>
		/// Sets direction mode for a single pin.
		/// </summary>
		/// <param name="pin">Bit index within the selected port (0-7).</param>
		/// <param name="port">Target port bank.</param>
		/// <param name="pinState">Desired pin mode.</param>
		public void SetPinMode( byte pin, Port port, PinMode pinState )
		{
			this.provider.SetDriveMode( ToPinIndex( port, pin ), this.ToDriveMode( pinState ) );
		}

		/// <summary>
		/// Sets pin directions for an entire port using a bitmask where 1 = output, 0 = input.
		/// </summary>
		/// <param name="portState">Output-state bitmask for the selected port.</param>
		/// <param name="port">Target port bank.</param>
		public void SetPortMode( byte portState, Port port )
		{
			this.provider.SetPortMode( portState, port );
		}

		/// <summary>
		/// Gets current direction state for an entire port as bitmask where 1 = output, 0 = input.
		/// </summary>
		/// <param name="port">Target port bank.</param>
		/// <returns>Port mode bitmask.</returns>
		public byte GetPortMode( Port port )
		{
			return unchecked(( byte )~this.ReadRegister( Register.IODIR, port ));
		}

		/// <summary>
		/// Sets port direction and applies pull-up mode for input pins.
		/// </summary>
		/// <param name="portState">Output-state bitmask for the selected port.</param>
		/// <param name="port">Target port bank.</param>
		/// <param name="pu">Pull-up mode; only <see cref="PinMode.InputPullUp"/> is applied.</param>
		public void SetPortMode( byte portState, Port port, PinMode pu )
		{
			this.provider.SetPortMode( portState, port, pu );
		}

		/// <summary>
		/// Sets output latch level for a single pin.
		/// </summary>
		/// <param name="pin">Bit index within the selected port (0-7).</param>
		/// <param name="port">Target port bank.</param>
		/// <param name="pinLevel">Target logic level.</param>
		public void SetPin( byte pin, Port port, PinLevel pinLevel )
		{
			byte olat = this.GetOutputLatch( port );
			byte mask = ( byte )( 1 << pin );

			if( pinLevel == PinLevel.High )
			{
				olat |= mask;
			}
			else
			{
				olat &= ( byte )~mask;
			}

			this.SetOutputLatch( olat, port );
		}

		/// <summary>
		/// Toggles output latch state for a single pin.
		/// </summary>
		/// <param name="pin">Bit index within the selected port (0-7).</param>
		/// <param name="port">Target port bank.</param>
		public void TogglePin( byte pin, Port port )
		{
			byte olat = this.GetOutputLatch( port );
			byte mask = ( byte )( 1 << pin );

			if( ( olat & mask ) == 0 )
			{
				olat |= mask;
			}
			else
			{
				olat &= ( byte )~mask;
			}

			this.SetOutputLatch( olat, port );
		}

		/// <summary>
		/// Sets pin mode and output level in sequence.
		/// </summary>
		/// <param name="pin">Bit index within the selected port (0-7).</param>
		/// <param name="port">Target port bank.</param>
		/// <param name="pinState">Desired mode.</param>
		/// <param name="pinLevel">Desired level.</param>
		public void SetPin( byte pin, Port port, PinMode pinState, PinLevel pinLevel )
		{
			this.SetPinMode( pin, port, pinState );
			this.SetPin( pin, port, pinLevel );
		}

		/// <summary>
		/// Sets all output latches on the specified port to the same level.
		/// </summary>
		/// <param name="port">Target port bank.</param>
		/// <param name="pinLevel">Level applied to all 8 bits.</param>
		public void SetAllPins( Port port, PinLevel pinLevel )
		{
			this.SetOutputLatch( pinLevel == PinLevel.High ? ( byte )0xFF : ( byte )0x00, port );
		}

		/// <summary>
		/// Writes a raw output latch value to one port.
		/// </summary>
		/// <param name="olat">8-bit output latch value.</param>
		/// <param name="port">Target port bank.</param>
		public void SetPort( byte olat, Port port )
		{
			this.SetOutputLatch( olat, port );
		}

		/// <summary>
		/// Reads live GPIO input/output levels for one port.
		/// </summary>
		/// <param name="port">Target port bank.</param>
		/// <returns>8-bit GPIO state.</returns>
		public byte GetPort( Port port )
		{
			return this.ReadRegister( Register.GPIO, port );
		}

		/// <summary>
		/// Reads the output latch register for one port.
		/// </summary>
		/// <param name="port">Target port bank.</param>
		/// <returns>8-bit latch value.</returns>
		public byte GetOutputLatch( Port port )
		{
			return this.ReadRegister( Register.OLAT, port );
		}

		/// <summary>
		/// Writes output latches for both port banks.
		/// </summary>
		/// <param name="portLevelA">Port A latch value.</param>
		/// <param name="portLevelB">Port B latch value.</param>
		public void SetPort( byte portLevelA, byte portLevelB )
		{
			this.SetOutputLatch( portLevelA, Port.A );
			this.SetOutputLatch( portLevelB, Port.B );
		}

		/// <summary>
		/// Applies port direction and latch value in sequence.
		/// </summary>
		/// <param name="portState">Direction bitmask where 1 = output, 0 = input.</param>
		/// <param name="portLevel">Output latch value.</param>
		/// <param name="port">Target port bank.</param>
		public void SetPort( byte portState, byte portLevel, Port port )
		{
			this.SetPortMode( portState, port );
			this.SetOutputLatch( portLevel, port );
		}

		/// <summary>
		/// Enables or disables pull-up for a single pin.
		/// </summary>
		/// <param name="pin">Bit index within the selected port (0-7).</param>
		/// <param name="port">Target port bank.</param>
		/// <param name="pinLevel">High to enable pull-up; low to disable.</param>
		public void SetPinPullUp( byte pin, Port port, PinLevel pinLevel )
		{
			byte gppu = this.GetPortPullUp( port );
			byte mask = ( byte )( 1 << pin );

			if( pinLevel == PinLevel.High )
			{
				gppu |= mask;
			}
			else
			{
				gppu &= ( byte )~mask;
			}

			this.SetPortPullUp( gppu, port );
		}

		/// <summary>
		/// Sets pull-up configuration for all pins on a port.
		/// </summary>
		/// <param name="pulledUpPins">Bitmask where 1 enables pull-up.</param>
		/// <param name="port">Target port bank.</param>
		public void SetPortPullUp( byte pulledUpPins, Port port )
		{
			this.WriteRegister( Register.GPPU, port, pulledUpPins );
		}

		/// <summary>
		/// Gets pull-up enable mask for a port.
		/// </summary>
		/// <param name="port">Target port bank.</param>
		/// <returns>Bitmask where 1 means pull-up enabled.</returns>
		public byte GetPortPullUp( Port port )
		{
			return this.ReadRegister( Register.GPPU, port );
		}

		/// <summary>
		/// Reads a single pin state from the GPIO register.
		/// </summary>
		/// <param name="pin">Bit index within the selected port (0-7).</param>
		/// <param name="port">Target port bank.</param>
		/// <returns><see langword="true"/> when the pin is high; otherwise <see langword="false"/>.</returns>
		public bool GetPin( byte pin, Port port )
		{
			byte result = this.ReadRegister( Register.GPIO, port );
			result &= ( byte )( 1 << pin );
			return result != 0;
		}

		/// <summary>
		/// Configures interrupt output polarity.
		/// </summary>
		/// <param name="level">Non-zero for active-high; zero for active-low.</param>
		public void SetInterruptPinPol( byte level )
		{
			this.provider.SetInterruptPinPol( level );
		}

		/// <summary>
		/// Configures interrupt output as open-drain or active driver.
		/// </summary>
		/// <param name="openDrain">Non-zero to enable open-drain output.</param>
		public void SetIntOdr( byte openDrain )
		{
			this.provider.SetIntOdr( openDrain );
		}

		/// <summary>
		/// Enables or disables mirrored interrupt behavior between both ports.
		/// </summary>
		/// <param name="mirrored">Non-zero to mirror INTA/INTB; zero to keep separate.</param>
		public void SetIntMirror( byte mirrored )
		{
			this.provider.SetIntMirror( mirrored );
		}

		/// <summary>
		/// Enables interrupt-on-change for a single input pin.
		/// </summary>
		/// <param name="pin">Bit index within the selected port (0-7).</param>
		/// <param name="port">Target port bank.</param>
		public void SetInterruptOnChangePin( byte pin, Port port )
		{
			this.provider.SetInterruptOnChangePin( pin, port );
		}

		/// <summary>
		/// Enables interrupt-on-compare-to-default for a single input pin.
		/// </summary>
		/// <param name="pin">Bit index within the selected port (0-7).</param>
		/// <param name="port">Target port bank.</param>
		/// <param name="pinIntLevel">Default comparison level (0 = low, non-zero = high).</param>
		public void SetInterruptOnDefValDevPin( byte pin, Port port, byte pinIntLevel )
		{
			this.provider.SetInterruptOnDefValDevPin( pin, port, pinIntLevel );
		}

		/// <summary>
		/// Enables interrupt-on-change for selected input pins on a port.
		/// </summary>
		/// <param name="intOnChangePins">Bitmask of pins to enable.</param>
		/// <param name="port">Target port bank.</param>
		public void SetInterruptOnChangePort( byte intOnChangePins, Port port )
		{
			this.provider.SetInterruptOnChangePort( intOnChangePins, port );
		}

		/// <summary>
		/// Enables interrupt-on-default-value compare for selected pins on a port.
		/// </summary>
		/// <param name="intPins">Bitmask of pins to enable.</param>
		/// <param name="port">Target port bank.</param>
		/// <param name="defVal">Default comparison bitmask.</param>
		public void SetInterruptOnDefValDevPort( byte intPins, Port port, byte defVal )
		{
			this.provider.SetInterruptOnDefValDevPort( intPins, port, defVal );
		}

		/// <summary>
		/// Disables all interrupt sources on the specified port.
		/// </summary>
		/// <param name="port">Target port bank.</param>
		public void DeleteAllInterruptsOnPort( Port port )
		{
			this.provider.DeleteAllInterruptsOnPort( port );
		}

		/// <summary>
		/// Sets input polarity inversion for one pin.
		/// </summary>
		/// <param name="pin">Bit index within the selected port (0-7).</param>
		/// <param name="port">Target port bank.</param>
		/// <param name="ipolState">Non-zero to invert input polarity.</param>
		public void SetIpolPin( byte pin, Port port, byte ipolState )
		{
			this.provider.SetIpolPin( pin, port, ipolState != 0 );
		}

		/// <summary>
		/// Sets input polarity inversion mask for an entire port.
		/// </summary>
		/// <param name="ipol">Bitmask where 1 means inverted polarity.</param>
		/// <param name="port">Target port bank.</param>
		public void SetIpolPort( byte ipol, Port port )
		{
			this.provider.SetIpolPort( ipol, port );
		}

		/// <summary>
		/// Gets current input polarity inversion mask for a port.
		/// </summary>
		/// <param name="port">Target port bank.</param>
		/// <returns>Input polarity inversion bitmask.</returns>
		public byte GetIpolPort( Port port )
		{
			return this.provider.GetIpolPort( port );
		}

		/// <summary>
		/// Gets the interrupt flag register for the specified port.
		/// </summary>
		/// <param name="port">Target port bank.</param>
		/// <returns>Bitmask of pins that triggered an interrupt.</returns>
		public byte GetIntFlag( Port port )
		{
			return this.provider.GetIntFlag( port );
		}

		/// <summary>
		/// Gets the captured GPIO value recorded when interrupt was asserted.
		/// </summary>
		/// <param name="port">Target port bank.</param>
		/// <returns>Captured pin-state bitmask.</returns>
		public byte GetIntCap( Port port )
		{
			return this.provider.GetIntCap( port );
		}

		/// <summary>
		/// Placeholder for SPI clock changes when transport is externally configured.
		/// </summary>
		/// <param name="clock">Requested SPI clock frequency in Hz.</param>
		public void SetSPIClockSpeed( uint clock )
		{
		}

		/// <summary>
		/// Restores MCP23017 register defaults managed by the provider.
		/// </summary>
		public void SoftReset()
		{
			this.provider.ResetDevice();
		}

		/// <summary>
		/// Probes I2C communication health.
		/// </summary>
		/// <returns>0 when communication works; otherwise 1. Always 0 for SPI mode.</returns>
		public byte I2cConnectionError()
		{
			if( this.useSpi )
			{
				return 0;
			}

			try
			{
				_ = this.ReadRegister( Register.IODIR, Port.A );
				return 0;
			}
			catch
			{
				return 1;
			}
		}

		/// <summary>
		/// Releases controller/provider resources and unsubscribes interrupt hooks.
		/// </summary>
		public void Dispose()
		{
			if( this.disposed )
			{
				return;
			}

			this.disposed = true;

			this.Controller.Dispose();
			this.provider.Dispose();
		}

		/// <summary>
		/// Converts a MCP23017 port/pin pair to the linear pin index used by the driver (0-15).
		/// Port A maps to indices 0-7, and Port B maps to indices 8-15.
		/// </summary>
		/// <param name="port">The MCP23017 port containing the pin.</param>
		/// <param name="pin">The pin number within the selected port (0-7).</param>
		/// <returns>The absolute pin index in the combined 16-pin address space.</returns>
		private static int ToPinIndex( Port port, byte pin )
		{
			return ( port == Port.A ? 0 : 8 ) + pin;
		}

		/// <summary>
		/// Converts a register and port selection into the corresponding register address.
		/// </summary>
		/// <param name="register">Base register identifier.</param>
		/// <param name="port">Port selector used to choose the address offset.</param>
		/// <returns>Register address computed as the register index multiplied by two, with an additional offset of one for Port.B.</returns>
		private static byte ToRegisterAddress( Register register, Port port )
		{
			return ( byte )( ( ( byte )register * 2 ) + ( port == Port.B ? 1 : 0 ) );
		}

		/// <summary>
		/// Converts a `PinMode` value to the corresponding `GpioPinDriveMode`.
		/// </summary>
		/// <param name="pinState">The pin mode to convert.</param>
		/// <returns>The matching `GpioPinDriveMode`; returns `GpioPinDriveMode.Input` for values other than `PinMode.Output` and
		/// `PinMode.InputPullUp`.</returns>
		private GpioPinDriveMode ToDriveMode( PinMode pinState )
		{
			switch( pinState )
			{
				case PinMode.Output:
					return GpioPinDriveMode.Output;
				case PinMode.InputPullUp:
					return GpioPinDriveMode.InputPullUp;
				default:
					return GpioPinDriveMode.Input;
			}
		}

		/// <summary>
		/// Writes the output latch value to the OLAT register for the specified port.
		/// </summary>
		/// <param name="olat">Output latch value to write.</param>
		/// <param name="port">Port whose OLAT register is updated.</param>
		private void SetOutputLatch( byte olat, Port port )
		{
			this.WriteRegister( Register.OLAT, port, olat );
		}

		/// <summary>
		/// Reads the value of a register for the specified port.
		/// </summary>
		/// <remarks>Builds the register address from the register and port, then reads the raw register
		/// value.</remarks>
		/// <param name="register">Register to read.</param>
		/// <param name="port">Port that selects the register bank.</param>
		/// <returns>Value read from the addressed register.</returns>
		private byte ReadRegister( Register register, Port port )
		{
			return this.ReadRegisterRaw( ToRegisterAddress( register, port ) );
		}

		/// <summary>
		/// Writes a byte value to the register address resolved from the specified register and port.
		/// </summary>
		/// <param name="register">Register identifier used to resolve the target address.</param>
		/// <param name="port">Port associated with the register address resolution.</param>
		/// <param name="value">Byte value written to the resolved register address.</param>
		private void WriteRegister( Register register, Port port, byte value )
		{
			this.WriteRegisterRaw( ToRegisterAddress( register, port ), value );
		}

		/// <summary>
		/// Reads a raw byte value from the specified register using the active communication interface.
		/// </summary>
		/// <param name="register">Register address to read.</param>
		/// <returns>The byte value read from the register.</returns>
		private byte ReadRegisterRaw( byte register )
		{
			if( this.useSpi )
			{
				return this.ReadSpi( register );
			}

			return this.ReadI2c( register );
		}

		/// <summary>
		/// Writes a raw value to the specified register using the configured bus interface.
		/// </summary>
		/// <remarks>Uses SPI when configured; otherwise uses I2C.</remarks>
		/// <param name="register">Register address to write.</param>
		/// <param name="value">Byte value to write to the register.</param>
		private void WriteRegisterRaw( byte register, byte value )
		{
			if( this.useSpi )
			{
				this.WriteSpi( register, value );
				return;
			}

			this.WriteI2c( register, value );
		}

		/// <summary>
		/// Writes two raw data bytes to the specified device register using the configured communication interface.
		/// </summary>
		/// <remarks>Uses SPI when SPI mode is enabled; otherwise uses I2C.</remarks>
		/// <param name="register">Register address to write.</param>
		/// <param name="valueA">First data byte to write.</param>
		/// <param name="valueB">Second data byte to write.</param>
		private void WriteRegisterRaw( byte register, byte valueA, byte valueB )
		{
			if( this.useSpi )
			{
				this.WriteSpi( register, valueA, valueB );
				return;
			}

			this.WriteI2c( register, valueA, valueB );
		}

		/// <summary>
		/// Reads a single byte from the specified I2C register.
		/// </summary>
		/// <remarks>Attempts a combined write/read operation first, then falls back to separate write and read
		/// operations.</remarks>
		/// <param name="register">The register address to read from.</param>
		/// <returns>The byte value read from the specified register.</returns>
		/// <exception cref="NotSupportedException">Thrown when the I2C device does not support a compatible read operation.</exception>
		private byte ReadI2c( byte register )
		{
			byte[] buffer = new byte[ 1 ];
			byte[] writeBuffer = new byte[] { register };

			MethodInfo writeReadMethod = this.GetI2cMethod(
				ref this.cachedI2cWriteReadMethod,
				[ "WriteReadPartial", "WriteRead" ],
				typeof( byte[] ),
				typeof( byte[] ) );

			if( writeReadMethod != null )
			{
				writeReadMethod.Invoke( this.i2cDevice, new object[] { writeBuffer, buffer } );
				return buffer[ 0 ];
			}

			MethodInfo writeMethod = this.GetI2cMethod(
				ref this.cachedI2cWriteMethod,
				[ "WritePartial", "Write" ],
				typeof( byte[] ) );

			MethodInfo readMethod = this.GetI2cMethod(
				ref this.cachedI2cReadMethod,
				[ "ReadPartial", "Read" ],
				typeof( byte[] ) );

			if( writeMethod != null && readMethod != null )
			{
				writeMethod.Invoke( this.i2cDevice, new object[] { writeBuffer } );
				readMethod.Invoke( this.i2cDevice, new object[] { buffer } );
				return buffer[ 0 ];
			}

			throw new NotSupportedException( "Das I2C-Gerät unterstützt kein Lesen." );
		}

		/// <summary>
		/// Writes a register-value pair to the I2C device.
		/// </summary>
		/// <remarks>Attempts a direct write operation first, then falls back to a write-read operation if
		/// needed.</remarks>
		/// <param name="register">Register address to write.</param>
		/// <param name="value">Value to write to the register.</param>
		/// <exception cref="NotSupportedException">Thrown when the I2C device does not provide a supported write operation.</exception>
		private void WriteI2c( byte register, byte value )
		{
			byte[] buffer = new byte[] { register, value };

			MethodInfo writeMethod = this.GetI2cMethod(
				ref this.cachedI2cWriteMethod,
				[ "WritePartial", "Write" ],
				typeof( byte[] ) );

			if( writeMethod != null )
			{
				writeMethod.Invoke( this.i2cDevice, new object[] { buffer } );
				return;
			}

			MethodInfo writeReadMethod = this.GetI2cMethod(
				ref this.cachedI2cWriteReadMethod,
				[ "WriteReadPartial", "WriteRead" ],
				typeof( byte[] ),
				typeof( byte[] ) );

			if( writeReadMethod != null )
			{
				byte[] readBuffer = new byte[ 1 ];
				writeReadMethod.Invoke( this.i2cDevice, new object[] { buffer, readBuffer } );
				return;
			}

			throw new NotSupportedException( "The I2C device does not support writing." );
		}

		/// <summary>
		/// Writes a register address followed by two data bytes to the I2C device.
		/// </summary>
		/// <remarks>Attempts a direct write first, then falls back to a write-read call with a one-byte read buffer
		/// when direct write is unavailable.</remarks>
		/// <param name="register">Register address to write.</param>
		/// <param name="valueA">First data byte to write.</param>
		/// <param name="valueB">Second data byte to write.</param>
		/// <exception cref="NotSupportedException">Thrown when the I2C device exposes neither a write method nor a write-read method that can be used to perform the
		/// write operation.</exception>
		private void WriteI2c( byte register, byte valueA, byte valueB )
		{
			byte[] buffer = new byte[] { register, valueA, valueB };

			MethodInfo writeMethod = this.GetI2cMethod(
				ref this.cachedI2cWriteMethod,
				[ "WritePartial", "Write" ],
				typeof( byte[] ) );

			if( writeMethod != null )
			{
				writeMethod.Invoke( this.i2cDevice, new object[] { buffer } );
				return;
			}

			MethodInfo writeReadMethod = this.GetI2cMethod(
				ref this.cachedI2cWriteReadMethod,
				[ "WriteReadPartial", "WriteRead" ],
				typeof( byte[] ),
				typeof( byte[] ) );

			if( writeReadMethod != null )
			{
				byte[] readBuffer = new byte[ 1 ];
				writeReadMethod.Invoke( this.i2cDevice, new object[] { buffer, readBuffer } );
				return;
			}

			throw new NotSupportedException( "The I2C device does not support writing." );
		}

		/// <summary>
		/// Gets the first matching I2C device method for the specified names and parameter types, using a cache to avoid
		/// repeated reflection.
		/// </summary>
		/// <remarks>Searches method names in the provided order and stops at the first match.</remarks>
		/// <param name="cache">Cached method information to reuse when available; updated with the resolved method when found.</param>
		/// <param name="methodNames">Method names to search in order on the I2C device type.</param>
		/// <param name="parameterTypes">Parameter type signature used to resolve each candidate method.</param>
		/// <returns>The cached or resolved method information, or null when no matching method is found or the device type is
		/// unavailable.</returns>
		private MethodInfo GetI2cMethod( ref MethodInfo cache, string[] methodNames, params Type[] parameterTypes )
		{
			if( cache != null )
			{
				return cache;
			}

			Type deviceType = i2cDevice?.GetType()!;

			if( deviceType == null )
			{
				return null!;
			}

			for( int i = 0; i < methodNames.Length; i++ )
			{
				cache = deviceType.GetMethod( methodNames[ i ], parameterTypes );
				if( cache != null )
				{
					return cache;
				}
			}

			return null!;
		}

		/// <summary>
		/// Reads a byte from the specified register over SPI.
		/// </summary>
		/// <remarks>Performs a full-duplex SPI transfer using a read opcode, the register address, and a trailing
		/// byte, then returns the third byte from the received buffer.</remarks>
		/// <param name="register">Register address to read.</param>
		/// <returns>Value returned from the register read operation.</returns>
		private byte ReadSpi( byte register )
		{
			byte[] writeBuffer = [ this.GetSpiReadOpcode(), register, 0x00 ];
			byte[] readBuffer = new byte[ 3 ];

			this.spiDevice.TransferFullDuplex( writeBuffer, readBuffer );
			return readBuffer[ 2 ];
		}

		/// <summary>
		/// Writes a byte value to a device register over SPI.
		/// </summary>
		/// <remarks>Sends a three-byte frame in the order: write opcode, register, value.</remarks>
		/// <param name="register">Register address to write.</param>
		/// <param name="value">Byte value to send to the register.</param>
		private void WriteSpi( byte register, byte value )
		{
			this.spiDevice.Write( [ this.GetSpiWriteOpcode(), register, value ] );
		}

		/// <summary>
		/// Writes two data bytes to the specified register over SPI using the device write opcode.
		/// </summary>
		/// <remarks>Sends four bytes in order: write opcode, register, valueA, valueB.</remarks>
		/// <param name="register">Register address to write.</param>
		/// <param name="valueA">First data byte to send.</param>
		/// <param name="valueB">Second data byte to send.</param>
		private void WriteSpi( byte register, byte valueA, byte valueB )
		{
			this.spiDevice.Write( [ this.GetSpiWriteOpcode(), register, valueA, valueB ] );
		}

		/// <summary>
		/// Gets the SPI write opcode derived from the configured device address.
		/// </summary>
		/// <remarks>Assumes the underlying SPI address is provided in address form before the R/W bit is
		/// applied.</remarks>
		/// <returns>The SPI opcode for a write transaction, created by left-shifting the address by one bit so the R/W bit is cleared.</returns>
		private byte GetSpiWriteOpcode()
		{
			return ( byte )( this.spiAddress << 1 );
		}

		/// <summary>
		/// Builds the SPI read opcode from the configured device address.
		/// </summary>
		/// <returns>An 8-bit opcode with the address in the upper bits and the read bit set to 1 in the least significant bit
		/// position.</returns>
		private byte GetSpiReadOpcode()
		{
			return ( byte )( ( this.spiAddress << 1 ) | 0x01 );
		}
	}
}
