package shortpair

import "github.com/bytemare/opaque"

func configuration(device, fingerprint string) *opaque.Configuration {
	c := opaque.DefaultConfiguration()
	c.Context = []byte("ScreenBridge/pin-v3/" + device + "/" + fingerprint)
	return c
}

type Window struct {
	server *opaque.Server
	record *opaque.ClientRecord
}

// A pairing-code window has its own ephemeral OPAQUE credential. It is not
// stored with the long-lived authorization assigned to each successful host.
func NewWindow(code, device, fingerprint string) (*Window, error) {
	c := configuration(device, fingerprint)
	server, err := c.Server()
	if err != nil {
		return nil, err
	}
	client, err := c.Client()
	if err != nil {
		return nil, err
	}
	defer client.ClearState()
	private, public := c.KeyGen()
	if err := server.SetKeyMaterial(&opaque.ServerKeyMaterial{
		PrivateKey: private, PublicKeyBytes: public.Encode(), OPRFGlobalSeed: c.GenerateOPRFSeed(),
	}); err != nil {
		return nil, err
	}
	request, err := client.RegistrationInit([]byte(code))
	if err != nil {
		return nil, err
	}
	id := opaque.RandomBytes(32)
	response, err := server.RegistrationResponse(request, id, nil)
	if err != nil {
		return nil, err
	}
	record, _, err := client.RegistrationFinalize(response, nil, nil)
	if err != nil {
		return nil, err
	}
	return &Window{server: server, record: &opaque.ClientRecord{
		CredentialIdentifier: id, RegistrationRecord: record,
	}}, nil
}

func (w *Window) Start(data []byte) (response, expectedClientMAC []byte, err error) {
	ke1, err := w.server.Deserialize.KE1(data)
	if err != nil {
		return nil, nil, err
	}
	ke2, result, err := w.server.GenerateKE2(ke1, w.record)
	if err != nil {
		return nil, nil, err
	}
	return ke2.Serialize(), result.ClientMAC, nil
}

func (w *Window) Finish(data, expectedClientMAC []byte) error {
	ke3, err := w.server.Deserialize.KE3(data)
	if err != nil {
		return err
	}
	return w.server.LoginFinish(ke3, expectedClientMAC)
}

type Client struct{ client *opaque.Client }

func Start(code, device, fingerprint string) (*Client, []byte, error) {
	c, err := configuration(device, fingerprint).Client()
	if err != nil {
		return nil, nil, err
	}
	ke1, err := c.GenerateKE1([]byte(code))
	if err != nil {
		c.ClearState()
		return nil, nil, err
	}
	return &Client{c}, ke1.Serialize(), nil
}

func (c *Client) Finish(data []byte) ([]byte, error) {
	defer c.client.ClearState()
	ke2, err := c.client.Deserialize.KE2(data)
	if err != nil {
		return nil, err
	}
	ke3, _, _, err := c.client.GenerateKE3(ke2, nil, nil)
	if err != nil {
		return nil, err
	}
	return ke3.Serialize(), nil
}
